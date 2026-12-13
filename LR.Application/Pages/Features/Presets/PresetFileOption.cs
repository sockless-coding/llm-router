using System.Text.Json;
using LR.Application.Pages.Features.Models;
using LR.Core.Models;

namespace LR.Application.Pages.Features.Presets;

/// <summary>
/// How a library file is shown in the preset form's companion-file pickers (projector, draft model).
/// A file's library name is its GGUF <c>general.name</c>, which a projector shares with the model it
/// belongs to, so these pickers label each file by what tells them apart: where it came from (the
/// Hugging Face repo, or its folder), its file name, quant and size.
/// </summary>
public sealed record PresetFileOption(LocalModel Model, string Source, string FileName, string Detail, string Directory, string? Repo)
{
    public static PresetFileOption For(LocalModel m)
    {
        var path = m.FilePath ?? "";
        var fileName = FileNameOf(path);
        var directory = DirectoryOf(path);
        var repo = m.Source == ModelSource.HuggingFace && !string.IsNullOrWhiteSpace(m.HfRepoId) ? m.HfRepoId.Trim() : null;
        var source = repo ?? (FileNameOf(directory) is { Length: > 0 } folder ? folder + "/" : "Other files");
        var detail = string.Join(" · ", new[]
        {
            m.QuantizationLevel,
            m.FileSizeBytes is null ? null : ModelDisplayFormat.FormatSize(m.FileSizeBytes),
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new PresetFileOption(m, source, fileName, detail, directory.ToLowerInvariant(), repo?.ToLowerInvariant());
    }

    /// <summary>"mmproj-F16.gguf — F16 · 850 MB".</summary>
    public string Label => Detail.Length > 0 ? $"{FileName} — {Detail}" : FileName;

    /// <summary>The options grouped for an &lt;optgroup&gt; per repo or folder, both in name order.</summary>
    public static IEnumerable<IGrouping<string, PresetFileOption>> Grouped(IEnumerable<LocalModel> models)
        => models.Select(For)
            .OrderBy(o => o.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.FileName, StringComparer.OrdinalIgnoreCase)
            .GroupBy(o => o.Source, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The number of MTP (next-token prediction) layers built into a GGUF, from its
    /// <c>{arch}.nextn_predict_layers</c> key, which llama.cpp's <c>draft-mtp</c> needs; null when unknown.
    /// </summary>
    public static int? MtpLayers(LocalModel m)
    {
        if (m.Format != ModelFormat.Gguf || string.IsNullOrEmpty(m.AllKvPairsJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(m.AllKvPairsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!p.Name.EndsWith(".nextn_predict_layers", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n)) return n;
                if (p.Value.ValueKind == JsonValueKind.String && int.TryParse(p.Value.GetString(), out n)) return n;
            }
            return 0;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file looks like a standalone MTP head, shipped beside the main model for llama.cpp's
    /// <c>draft-mtp</c> (e.g. unsloth's <c>mtp-gemma-4-31B-it-Q8_0.gguf</c>, architecture
    /// <c>gemma4-assistant</c>). Only a hint for ordering the picker: some full models also carry
    /// "MTP" in their name.
    /// </summary>
    public static bool LooksLikeMtpHead(LocalModel m)
    {
        if (m.Architecture?.EndsWith("-assistant", StringComparison.OrdinalIgnoreCase) == true)
            return true;
        var name = FileNameOf(m.FilePath ?? "");
        var i = name.IndexOf("mtp", StringComparison.OrdinalIgnoreCase);
        return i >= 0
            && (i == 0 || !char.IsLetterOrDigit(name[i - 1]))
            && (i + 3 >= name.Length || !char.IsLetterOrDigit(name[i + 3]));
    }

    /// <summary>A path's file name; split on both separators, as a remote agent's paths may be either kind.</summary>
    public static string FileNameOf(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var i = trimmed.LastIndexOfAny(['/', '\\']);
        return i >= 0 ? trimmed[(i + 1)..] : trimmed;
    }

    /// <summary>A path's folder with forward slashes, for comparing a model's folder with its companions'.</summary>
    public static string DirectoryOf(string path)
    {
        var normalized = path.Replace('\\', '/');
        var i = normalized.LastIndexOf('/');
        return i > 0 ? normalized[..i] : "";
    }
}
