using System.Text.Json;

using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class ViewModelPatcherTests
{
    private sealed class Form
    {
        public string Name { get; set; } = "";
        public int? ContextSize { get; set; }
        public float? Temperature { get; set; }
        public bool? Jinja { get; set; }
        public bool KeepLoaded { get; set; }
        public Guid ServerId { get; set; }
        public string? ApiKey { get; set; }
        public Dictionary<string, string> EngineSettings { get; set; } = new() { ["a"] = "1", ["b"] = "2" };
        public List<string> NotSupported { get; set; } = [];
    }

    private static Dictionary<string, JsonElement> Values(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void Applies_ConvertingNumbersBooleansAndStrings()
    {
        var form = new Form { ContextSize = 4096 };
        var changes = ViewModelPatcher.Apply(form, Values("""{"contextsize": "32768", "Temperature": 0.6, "Jinja": "on", "Name": "qwen"}"""), out var errors);

        Assert.Empty(errors);
        Assert.Equal(32768, form.ContextSize);
        Assert.Equal(0.6f, form.Temperature);
        Assert.True(form.Jinja);
        Assert.Equal("qwen", form.Name);
        Assert.Contains(changes, c => c is { Field: "ContextSize", From: "4096", To: "32768" });
    }

    [Fact]
    public void UnknownExcludedAndUnconvertible_AreReportedAndSkipped()
    {
        var form = new Form();
        ViewModelPatcher.Apply(form, Values("""{"Nope": 1, "ApiKey": "secret", "ContextSize": "lots", "NotSupported": []}"""), out var errors, excluded: ["ApiKey"]);

        Assert.Equal(4, errors.Count);
        Assert.Null(form.ApiKey);
        Assert.Null(form.ContextSize);
    }

    [Fact]
    public void Null_ClearsNullable_ButNotValueType()
    {
        var form = new Form { ContextSize = 8192 };
        ViewModelPatcher.Apply(form, Values("""{"ContextSize": null, "KeepLoaded": null}"""), out var errors);

        Assert.Null(form.ContextSize);
        Assert.Single(errors);
    }

    [Fact]
    public void Dictionary_IsMerged()
    {
        var form = new Form();
        var changes = ViewModelPatcher.Apply(form, Values("""{"EngineSettings": {"b": null, "c": 3}}"""), out var errors);

        Assert.Empty(errors);
        Assert.Equal(new Dictionary<string, string> { ["a"] = "1", ["c"] = "3" }, form.EngineSettings);
        Assert.Single(changes);
    }

    [Fact]
    public void UnchangedValue_IsNotReportedAsChange()
    {
        var form = new Form { ContextSize = 8192 };
        var changes = ViewModelPatcher.Apply(form, Values("""{"ContextSize": 8192}"""), out _);
        Assert.Empty(changes);
    }
}

public class SecretRedactorTests
{
    [Theory]
    [InlineData("llama-server -m x.gguf --api-key abc123 --port 8080", "llama-server -m x.gguf --api-key [redacted] --port 8080")]
    [InlineData("--hf-token=hf_abcdefghijklmnopqrstuvwxyz", "--hf-token=[redacted]")]
    [InlineData("HF_TOKEN=whatever", "HF_TOKEN=[redacted]")]
    [InlineData("{\"api_key\": \"sk-1234\"}", "{\"api_key\": \"[redacted]\"}")]
    [InlineData("Authorization: Bearer abcdefghijkl", "Authorization: Bearer [redacted]")]
    [InlineData("token lr-AbCdEfGhIjKlMnOpQrStUv used", "token [redacted] used")]
    public void Masks_Secrets(string input, string expected)
    {
        Assert.DoesNotContain("abc123", SecretRedactor.Redact(input));
        Assert.Equal(expected, SecretRedactor.Redact(input));
    }

    [Fact]
    public void Leaves_OrdinaryText()
    {
        const string text = "Loaded model qwen3-8b-q4_k_m.gguf with 99 layers on CUDA0, ctx 32768";
        Assert.Equal(text, SecretRedactor.Redact(text));
    }

    [Theory]
    [InlineData("ApiKey", true)]
    [InlineData("HF_TOKEN", true)]
    [InlineData("ContextSize", false)]
    public void Recognizes_SecretNames(string name, bool secret) =>
        Assert.Equal(secret, SecretRedactor.IsSecretName(name));
}
