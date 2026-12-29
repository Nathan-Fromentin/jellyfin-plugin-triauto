using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TriAuto.Services;

/// <summary>Une archive et tous ses volumes, dans l'ordre.</summary>
public sealed record ArchiveSet(string Stem, List<FileInfo> Volumes, string? Problem)
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Part = new(@"^(?<stem>.+)\.part(?<n>\d{1,4})\.rar$", Opt);
    private static readonly Regex Numbered = new(@"^(?<stem>.+)\.(?<type>7z|zip|rar)\.(?<n>\d{3})$", Opt);
    private static readonly Regex OldRar = new(@"^(?<stem>.+)\.(?<letter>[r-y])(?<n>\d{2})$", Opt);
    private static readonly Regex SplitZip = new(@"^(?<stem>.+)\.z(?<n>\d{2})$", Opt);
    private static readonly Regex Single = new(@"^(?<stem>.+)\.(?<type>7z|zip|rar)$", Opt);

    public string First => Volumes[0].FullName;

    /// <summary>Regroupe les volumes d'un même dossier.</summary>
    public static List<ArchiveSet> Group(IEnumerable<FileInfo> files)
    {
        var groups = new Dictionary<string, SortedDictionary<int, FileInfo>>();
        var stems = new Dictionary<string, string>();
        foreach (var file in files)
        {
            if (Describe(file.Name) is not { } d)
            {
                continue;
            }

            var key = file.DirectoryName + "|" + d.Kind + "|" + d.Stem;
            if (!groups.TryGetValue(key, out var volumes))
            {
                groups[key] = volumes = new SortedDictionary<int, FileInfo>();
                stems[key] = d.Stem;
            }

            volumes.TryAdd(d.Order, file);
        }

        return groups.Select(g => new ArchiveSet(stems[g.Key], g.Value.Values.ToList(), Check(g.Key, g.Value.Keys.ToList()))).ToList();
    }

    private static string? Check(string key, List<int> orders)
    {
        if (orders[0] != 0)
        {
            return "archive incomplète : premier volume manquant";
        }

        if (orders[^1] != orders.Count - 1)
        {
            return "archive incomplète : un volume manque";
        }

        return orders.Count > 1 && key.Contains("|zip|", StringComparison.Ordinal) ? "ZIP découpé en .z01 non pris en charge" : null;
    }

    private static (string Kind, string Stem, int Order)? Describe(string name)
    {
        var m = Part.Match(name);
        if (m.Success)
        {
            return ("part", m.Groups["stem"].Value, Number(m) - 1);
        }

        m = Numbered.Match(name);
        if (m.Success)
        {
            return ("n" + m.Groups["type"].Value.ToLowerInvariant(), m.Groups["stem"].Value, Number(m) - 1);
        }

        m = OldRar.Match(name);
        if (m.Success)
        {
            var letter = char.ToLowerInvariant(m.Groups["letter"].Value[0]) - 'r';
            return ("rar", m.Groups["stem"].Value, 1 + (letter * 100) + Number(m));
        }

        m = SplitZip.Match(name);
        if (m.Success)
        {
            return ("zip", m.Groups["stem"].Value, Number(m));
        }

        m = Single.Match(name);
        return m.Success ? (m.Groups["type"].Value.ToLowerInvariant(), m.Groups["stem"].Value, 0) : null;
    }

    private static int Number(Match m) => int.Parse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
}
