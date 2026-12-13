using LR.Core.Models;
using LR.Providers.LlamaCpp;

namespace LR.Core.Tests.Providers;

public class LlamaCppArgBuilderTests
{
    private static List<string> Build(ModelPreset preset)
    {
        preset.ModelPath = "m.gguf";
        return new LlamaCppArgBuilder { Port = 8080 }.Build(preset);
    }

    /// <summary>
    /// llama-server has no --no-embeddings, --no-reranking or --no-props and refuses to start on
    /// them, so "disabled" (the default) must emit nothing.
    /// </summary>
    [Fact]
    public void DisabledEmbeddingsRerankingAndPropsEmitNoFlag()
    {
        var args = Build(new ModelPreset { Embeddings = false, Reranking = false, PropsEndpoint = false });

        Assert.DoesNotContain(args, a => a is "--no-embeddings" or "--no-reranking" or "--no-props"
            or "--embeddings" or "--reranking" or "--props");
    }

    [Fact]
    public void EnabledEmbeddingsRerankingAndPropsEmitTheirFlag()
    {
        var args = Build(new ModelPreset { Embeddings = true, Reranking = true, PropsEndpoint = true });

        Assert.Contains("--embeddings", args);
        Assert.Contains("--reranking", args);
        Assert.Contains("--props", args);
    }

    [Fact]
    public void EmitsTheNewerSettings()
    {
        var args = Build(new ModelPreset
        {
            NCpuFfn = 4,
            MoeCacheMib = 2048,
            MoeCacheCpuShare = 0.25f,
            OpOffload = false,
            NoHost = true,
            LazyMode = "on",
            AdaptiveTarget = 0.5f,
            BackendSampling = true,
            SpecDraftNUbatch = 128,
            SpecDraftSampling = "probabilistic",
            SpecDraftBackendSampling = false,
            SpecDraftCpuMoe = true,
            SpecDraftNCpuMoe = 2,
            CheckpointMinStep = 1024,
            MediaAllowPrivateUrls = true,
        });

        string? ValueOf(string flag) => args.IndexOf(flag) is var i and >= 0 && i + 1 < args.Count ? args[i + 1] : null;
        Assert.Equal("4", ValueOf("--n-cpu-ffn"));
        Assert.Equal("2048", ValueOf("--moe-cache-mib"));
        Assert.Equal("0.25", ValueOf("--moe-cache-cpu-share"));
        Assert.Contains("--no-op-offload", args);
        Assert.Contains("--no-host", args);
        Assert.Equal("on", ValueOf("--lazy-mode"));
        Assert.Equal("0.5", ValueOf("--adaptive-target"));
        Assert.Contains("--backend-sampling", args);
        Assert.Equal("128", ValueOf("--spec-draft-n-ubatch"));
        Assert.Equal("probabilistic", ValueOf("--spec-draft-sampling"));
        Assert.Contains("--no-spec-draft-backend-sampling", args);
        Assert.Contains("--spec-draft-cpu-moe", args);
        Assert.Equal("2", ValueOf("--spec-draft-n-cpu-moe"));
        Assert.Equal("1024", ValueOf("--checkpoint-min-step"));
        Assert.Contains("--media-allow-private-urls", args);
    }

    [Fact]
    public void RouterDefaultsTurnTheWebUiOffAndMetricsOn()
    {
        var args = Build(new ModelPreset());

        Assert.Contains("--no-webui", args);
        Assert.Contains("--metrics", args);
    }

    [Fact]
    public void APresetCanOverrideTheRouterDefaults()
    {
        var args = Build(new ModelPreset { WebUi = true, MetricsEndpoint = false });

        Assert.Contains("--webui", args);
        Assert.DoesNotContain("--no-webui", args);
        Assert.DoesNotContain("--metrics", args);
    }

    [Fact]
    public void ExtraArgsGoLast()
    {
        var args = Build(new ModelPreset { ContextSize = 4096, ExtraArgs = "--prio 2  --tools all" });

        Assert.Equal(["--prio", "2", "--tools", "all"], args[^4..]);
    }

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("  --a 1   --b  ", new[] { "--a", "1", "--b" })]
    [InlineData("--chat-template-file \"C:\\My Templates\\t.jinja\"", new[] { "--chat-template-file", "C:\\My Templates\\t.jinja" })]
    [InlineData("--x 'a b' --y=\"c d\"", new[] { "--x", "a b", "--y=c d" })]
    [InlineData("--json-schema \"{\\\"type\\\": \\\"object\\\"}\"", new[] { "--json-schema", "{\"type\": \"object\"}" })]
    [InlineData("--empty \"\"", new[] { "--empty", "" })]
    public void SplitsExtraArgsLikeAShell(string line, string[] expected) =>
        Assert.Equal(expected, LlamaCppArgBuilder.SplitCommandLine(line));
}
