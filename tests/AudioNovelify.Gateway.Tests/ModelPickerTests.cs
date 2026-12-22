using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ModelPickerTests
{
    private static ProviderHealthResult Healthy(long latencyMs = 120) =>
        new(true, latencyMs, null, ["alpha", "beta-mini", "gamma-plus", "delta"]);

    private static ProviderHealthResult Offline =>
        new(false, 0, "HTTP 401 (Unauthorized)", []);

    [Fact]
    public void Fastest_prefers_fast_families_over_configured_model()
    {
        var ranked = ModelPicker.Rank(
            ["alpha", "beta-mini", "gamma-plus", "delta"],
            Healthy(),
            configuredModel: "delta",
            ModelSelectionPreference.Fastest);

        // beta-mini scores fast-family 2, so it leads even though delta is configured.
        Assert.Equal("beta-mini", ranked[0]);
        Assert.Contains("delta", ranked);
    }

    [Fact]
    public void Fastest_orders_fast_family_before_large_models()
    {
        var ranked = ModelPicker.Rank(
            ["delta", "gamma-plus", "alpha", "beta-mini"],
            Healthy(),
            configuredModel: null,
            ModelSelectionPreference.Fastest);

        // Fast-family score: beta-mini(2) > gamma-plus(1) > alpha/delta(0), alphabetical within ties.
        Assert.Equal(
            ["beta-mini", "gamma-plus", "alpha", "delta"],
            ranked);
    }

    [Fact]
    public void Cheapest_orders_small_models_first()
    {
        var ranked = ModelPicker.Rank(
            ["delta", "gamma-plus", "alpha", "beta-mini"],
            Healthy(),
            configuredModel: null,
            ModelSelectionPreference.Cheapest);

        // Tier 0: beta-mini (mini). Tier 2: gamma-plus (plus). Tier 3: alpha, delta alphabetical.
        Assert.Equal(
            ["beta-mini", "gamma-plus", "alpha", "delta"],
            ranked);
    }

    [Fact]
    public void Preferred_puts_configured_model_first_then_alphabetical()
    {
        var ranked = ModelPicker.Rank(
            ["delta", "gamma", "alpha", "beta"],
            Healthy(),
            configuredModel: "gamma",
            ModelSelectionPreference.Preferred);

        Assert.Equal(["gamma", "alpha", "beta", "delta"], ranked);
    }

    [Fact]
    public void Preferred_falls_back_to_alphabetical_when_configured_model_absent()
    {
        var ranked = ModelPicker.Rank(
            ["delta", "alpha", "charlie"],
            Healthy(),
            configuredModel: "missing-model",
            ModelSelectionPreference.Preferred);

        Assert.Equal(["alpha", "charlie", "delta"], ranked);
    }

    [Fact]
    public void Offline_health_demotes_configured_model_instead_of_trusting_it()
    {
        var ranked = ModelPicker.Rank(
            ["delta", "alpha", "beta"],
            Offline,
            configuredModel: "beta",
            ModelSelectionPreference.Preferred);

        // Unknown health: alphabetical, with the unverified configured model last.
        Assert.Equal(["alpha", "delta", "beta"], ranked);
    }

    [Fact]
    public void Offline_health_with_no_configured_model_is_purely_alphabetical()
    {
        var ranked = ModelPicker.Rank(
            ["charlie", "alpha", "bravo"],
            Offline,
            configuredModel: null,
            ModelSelectionPreference.Preferred);

        Assert.Equal(["alpha", "bravo", "charlie"], ranked);
    }

    [Fact]
    public void Ties_break_by_case_insensitive_name_then_input_order()
    {
        // Identical names differing only in case deduplicate (OrdinalIgnoreCase),
        // keeping the first occurrence.
        var ranked = ModelPicker.Rank(
            ["Alpha", "alpha", "beta"],
            Healthy(),
            configuredModel: null,
            ModelSelectionPreference.Preferred);

        Assert.Equal(["Alpha", "beta"], ranked);
    }

    [Fact]
    public void Whitespace_and_blank_candidates_are_dropped()
    {
        var ranked = ModelPicker.Rank(
            ["  ", "", "  beta  ", "alpha"],
            Healthy(),
            configuredModel: null,
            ModelSelectionPreference.Preferred);

        Assert.Equal(["alpha", "beta"], ranked);
    }

    [Fact]
    public void Null_health_is_treated_as_unknown_not_online()
    {
        var ranked = ModelPicker.Rank(
            ["beta", "alpha"],
            health: null,
            configuredModel: "beta",
            ModelSelectionPreference.Preferred);

        Assert.Equal(["alpha", "beta"], ranked);
    }

    [Fact]
    public void Empty_candidates_return_empty()
    {
        var ranked = ModelPicker.Rank([], Healthy(), configuredModel: "x");
        Assert.Empty(ranked);
    }
}