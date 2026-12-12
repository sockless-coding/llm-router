using LR.Core.Services;

namespace LR.Application.Shared;

/// <summary>Text and links for each <see cref="SetupStepKey"/>, shown by the setup checklist and empty states.</summary>
public sealed record SetupStepCopy(string Title, string Description, string Href, string Action);

public static class SetupGuide
{
    /// <summary>Cookie set when the dashboard checklist is dismissed (per browser).</summary>
    public const string DismissCookie = "lr-setup-dismissed";

    public static SetupStepCopy For(SetupStepKey key) => key switch
    {
        SetupStepKey.Engine => new(
            "Install an engine",
            "Download a prebuilt llama.cpp release (or another engine) for your GPU. Not sure which backend? The Devices page lists what your hardware supports.",
            "/Features/Engines/Index", "Open Engines"),
        SetupStepKey.Model => new(
            "Add a model",
            "Search and download a GGUF from Hugging Face, or import model files you already have.",
            "/Features/Models/HuggingFace", "Browse Hugging Face"),
        SetupStepKey.Server => new(
            "Create a server",
            "A server is one backend process: pick its engine and bind it to the install you just added.",
            "/Features/Servers/Create", "New server"),
        SetupStepKey.Preset => new(
            "Create a preset",
            "A preset is a launch configuration for a server: which model, context size, GPU layers, sampling. Its name is the model id clients ask for.",
            "/Features/Presets/Create", "New preset"),
        SetupStepKey.Running => new(
            "Start the server",
            "Start a server with one of its presets. Requests for a preset also start its server automatically.",
            "/Features/Servers/Index", "Open Servers"),
        SetupStepKey.FirstRequest => new(
            "Send a first request",
            "Try a preset in the Playground, or point a client (OpenAI SDK, Claude Code, Ollama apps) at the router.",
            "/Features/Connect/Index", "Connect a client"),
        SetupStepKey.ApiKey => new(
            "Require API keys (optional)",
            "Before exposing the routing port to other machines, create a key and turn on 'Require API key' in Settings.",
            "/Features/ApiKeys/Index", "Open API Keys"),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };
}
