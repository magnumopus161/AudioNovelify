using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AudioNovelify.UiTests;

/// <summary>Loopback stand-in for the OpenAI-compatible LLM and TTS endpoints, so tests stay offline.</summary>
internal sealed class FakeProviderServer : IDisposable
{
    public const string FirstLine = "The lighthouse keeper climbed the stairs.";
    public const string SecondLine = "Nobody answered the bell that night.";

    private readonly HttpListener _listener = new();

    public FakeProviderServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        BaseUrl = $"http://localhost:{port}/v1";
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    /// <summary>Request paths seen so far.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                var path = context.Request.Url!.AbsolutePath;
                Requests.Enqueue(path);
                var (type, body) = path switch
                {
                    "/v1/chat/completions" => ("application/json", ChatCompletion()),
                    "/v1/audio/speech" => ("audio/wav", SilentWav()),
                    _ => ("application/json", Encoding.UTF8.GetBytes("""{"data":[{"id":"fake-model"}]}""")),
                };
                context.Response.ContentType = type;
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Listener closed, or the app dropped a request while shutting down.
            }
        }
    }

    private static byte[] ChatCompletion()
    {
        var annotation = JsonSerializer.Serialize(new
        {
            chunks = new[]
            {
                new { speaker = "NARRATOR", text = FirstLine, emotion = "neutral", intensity = 0.5 },
                new { speaker = "NARRATOR", text = SecondLine, emotion = "neutral", intensity = 0.5 },
            },
            summary = "A quiet night at the lighthouse.",
        });
        return JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { message = new { content = annotation } } } });
    }

    /// <summary>0.2 s of 24 kHz mono 16-bit silence.</summary>
    private static byte[] SilentWav()
    {
        const int rate = 24000;
        var data = new byte[rate / 5 * 2];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + data.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data.Length);
        writer.Write(data);
        writer.Flush();
        return stream.ToArray();
    }

    public void Dispose() => _listener.Close();
}
