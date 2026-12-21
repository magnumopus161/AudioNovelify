using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.ImageStudio.Tests;

public class GoogleImageProviderTests
{
    private static readonly byte[] FakePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static string SuccessResponse(byte[]? imageBytes = null)
    {
        imageBytes ??= FakePng;
        return JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new
                    {
                        parts = new object[]
                        {
                            new { text = "Here is your image." },
                            new { inlineData = new { mimeType = "image/png", data = Convert.ToBase64String(imageBytes) } },
                        },
                    },
                    finishReason = "STOP",
                },
            },
        });
    }

    private static GoogleImageProvider MakeProvider(FakeHttpHandler handler, string model = "gemini-3.1-flash-image") =>
        new("test-api-key", model, httpMessageHandler: handler);

    [Fact]
    public async Task GeneratesImage_FromInlineData()
    {
        var handler = new FakeHttpHandler().EnqueueJson(SuccessResponse());
        var provider = MakeProvider(handler);

        var result = await provider.GenerateAsync(new ImageRequest { Prompt = "a girl on a bridge" });

        Assert.Equal("google-gemini", provider.Name);
        Assert.Equal("google-gemini", result.ProviderName);
        Assert.Equal("image/png", result.MimeType);
        Assert.Equal(FakePng, result.ImageBytes);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Contains("/v1beta/models/gemini-3.1-flash-image:generateContent", request.RequestUri!.ToString());
        Assert.True(request.Headers.Contains("x-goog-api-key"));

        var body = JsonDocument.Parse(handler.RequestBodies.Single()).RootElement;
        var parts = body.GetProperty("contents")[0].GetProperty("parts");
        var text = parts[0].GetProperty("text").GetString()!;
        Assert.Contains("anime light novel", text); // style preset embedded
        Assert.Contains("a girl on a bridge", text);

        var genConfig = body.GetProperty("generationConfig");
        Assert.Equal("IMAGE", genConfig.GetProperty("responseModalities")[0].GetString());
        Assert.NotNull(genConfig.GetProperty("imageConfig").GetProperty("aspectRatio").GetString());
    }

    [Fact]
    public async Task NegativePrompt_AppendedAsAvoidClause()
    {
        var handler = new FakeHttpHandler().EnqueueJson(SuccessResponse());
        var provider = MakeProvider(handler);

        await provider.GenerateAsync(new ImageRequest
        {
            Prompt = "scene",
            NegativePrompt = "gore, nsfw",
        });

        var body = JsonDocument.Parse(handler.RequestBodies.Single()).RootElement;
        var text = body.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!;
        Assert.Contains("Avoid: gore, nsfw", text);
    }

    [Fact]
    public async Task ReferenceImage_SentAsInlineDataPart_BeforeText()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tempFile, FakePng);
            var handler = new FakeHttpHandler().EnqueueJson(SuccessResponse());
            var provider = MakeProvider(handler);

            await provider.GenerateAsync(new ImageRequest
            {
                Prompt = "same character",
                ReferenceImagePath = tempFile,
            });

            var body = JsonDocument.Parse(handler.RequestBodies.Single()).RootElement;
            var parts = body.GetProperty("contents")[0].GetProperty("parts");
            Assert.Equal(2, parts.GetArrayLength());
            Assert.True(parts[0].TryGetProperty("inlineData", out _));
            Assert.Equal("image/png", parts[0].GetProperty("inlineData").GetProperty("mimeType").GetString());
            Assert.True(parts[1].TryGetProperty("text", out _));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task HttpError_ThrowsWithStatusCodeAndBody()
    {
        var handler = new FakeHttpHandler()
            .EnqueueJson("""{"error": {"message": "API key not valid", "status": "INVALID_ARGUMENT"}}""",
                HttpStatusCode.BadRequest);
        var provider = MakeProvider(handler);

        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("API key not valid", ex.Message);
        Assert.Contains("400", ex.Message);
    }

    [Fact]
    public async Task NoCandidates_SafetyBlock_Throws()
    {
        var handler = new FakeHttpHandler().EnqueueJson(
            """{"promptFeedback": {"blockReason": "SAFETY"}}""");
        var provider = MakeProvider(handler);

        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Contains("no candidates", ex.Message);
    }

    [Fact]
    public async Task CandidatesWithoutImagePart_Throws()
    {
        var handler = new FakeHttpHandler().EnqueueJson(
            """{"candidates": [{"content": {"parts": [{"text": "sorry"}]}, "finishReason": "IMAGE_SAFETY"}]}""");
        var provider = MakeProvider(handler);

        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Contains("no image part", ex.Message);
    }

    [Fact]
    public void Constructor_RejectsEmptyKey()
    {
        Assert.Throws<ArgumentException>(() => new GoogleImageProvider(""));
    }

    [Theory]
    [InlineData(1024, 1024, "1:1")]
    [InlineData(1920, 1080, "16:9")]
    [InlineData(1080, 1920, "9:16")]
    [InlineData(1536, 1024, "3:2")]
    public void AspectRatioMapping_PicksNearestBucket(int w, int h, string expected)
    {
        Assert.Equal(expected, GoogleImageProvider.MapAspectRatio(w, h));
    }

    [Theory]
    [InlineData(512, 512, "512")]
    [InlineData(1024, 768, "1K")]
    [InlineData(2048, 1024, "2K")]
    [InlineData(4096, 4096, "4K")]
    public void ImageSizeMapping_BucketsByLongestSide(int w, int h, string expected)
    {
        Assert.Equal(expected, GoogleImageProvider.MapImageSize(
            new ImageRequest { Prompt = "x", Width = w, Height = h }));
    }
}