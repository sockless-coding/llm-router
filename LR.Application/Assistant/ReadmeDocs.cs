using System.Reflection;
using System.Text;

namespace LR.Application.Assistant;

/// <summary>The repository README, embedded in the assembly, split by heading for the assistant's read_docs tool.</summary>
public static class ReadmeDocs
{
    private const int MaxSectionChars = 16_000;

    private static readonly Lazy<IReadOnlyList<Section>> Sections = new(Load);

    private sealed record Section(int Level, string Heading, string Body);

    public static string Read(string? section)
    {
        var sections = Sections.Value;
        if (sections.Count == 0)
            return "The README isn't available in this build.";

        if (string.IsNullOrWhiteSpace(section))
        {
            var toc = new StringBuilder("README sections (call read_docs with one of these):\n");
            foreach (var s in sections.Where(s => s.Level <= 3))
                toc.Append(new string(' ', (s.Level - 1) * 2)).Append("- ").AppendLine(s.Heading);
            return toc.ToString();
        }

        var query = section.Trim().TrimStart('#').Trim();
        var index = sections.ToList().FindIndex(s => s.Heading.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = sections.ToList().FindIndex(s => s.Heading.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return $"No README section matches '{query}'. Call read_docs without a section to list them.";

        // The section plus its subsections, up to the next heading of the same or a higher level.
        var start = sections[index];
        var text = new StringBuilder();
        text.Append(new string('#', start.Level)).Append(' ').AppendLine(start.Heading).AppendLine(start.Body);
        for (var i = index + 1; i < sections.Count && sections[i].Level > start.Level; i++)
            text.Append(new string('#', sections[i].Level)).Append(' ').AppendLine(sections[i].Heading).AppendLine(sections[i].Body);

        var result = text.ToString();
        return result.Length <= MaxSectionChars ? result : result[..MaxSectionChars] + "\n…[section truncated; ask for a subsection]";
    }

    private static IReadOnlyList<Section> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("README.md");
        if (stream is null)
            return [];
        using var reader = new StreamReader(stream);

        var sections = new List<Section>();
        int level = 0;
        string heading = "";
        var body = new StringBuilder();
        var inFence = false;

        void Flush()
        {
            if (level > 0)
                sections.Add(new Section(level, heading, body.ToString().Trim()));
            body.Clear();
        }

        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("```"))
                inFence = !inFence;

            var hashes = inFence ? 0 : line.TakeWhile(c => c == '#').Count();
            if (hashes is > 0 and <= 4 && line.Length > hashes && line[hashes] == ' ')
            {
                Flush();
                level = hashes;
                heading = line[(hashes + 1)..].Trim();
            }
            else
            {
                body.AppendLine(line);
            }
        }
        Flush();
        return sections;
    }
}
