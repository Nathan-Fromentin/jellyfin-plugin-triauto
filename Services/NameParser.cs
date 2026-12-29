using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TriAuto.Services;

public enum MediaKind
{
    Unknown,
    Movie,
    Episode
}

public sealed record ParsedName(MediaKind Kind, string Title, int? Year, int Season, bool AnimeHint);

/// <summary>Déduit le type, le titre et la saison à partir d'un nom de fichier.</summary>
public static class NameParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Publicité de site : "[ Torrent.com ] Titre" ou "www.site.tv - Titre"
    private static readonly Regex SiteTag = new(@"^(?:\[\s*(?:www\.)?[\w-]+\.[a-z]{2,6}\s*\]|www\.[\w-]+\.[a-z]{2,6}\s+-)[\s._-]*", Opt);

    // "[Equipe] Titre"
    private static readonly Regex Group = new(@"^\[(?<g>[^\]]+)\][\s._-]*", Opt);

    // S01E02, S01.E02
    private static readonly Regex SeasonEpisode = new(@"^(?<t>.*?)(?<![a-z0-9])S(?<s>\d{1,2})[\s._-]*E(?:P)?(?<e>\d{1,4})(?!\d)", Opt);

    // 1x02 (mais pas 1920x1080)
    private static readonly Regex Cross = new(@"^(?<t>.*?)(?<![a-z0-9])(?<s>\d{1,2})x(?<e>\d{2,3})(?![a-z0-9])", Opt);

    // Saison 1 Episode 2
    private static readonly Regex LongForm = new(@"^(?<t>.*?)(?<![a-z0-9])(?:saison|season)[\s._-]*(?<s>\d{1,2})[\s._-]+(?:[ée]pisode|ep|e)[\s._-]*(?<e>\d{1,4})(?!\d)", Opt);

    // Émission quotidienne : Titre.2026.05.12
    private static readonly Regex Daily = new(@"^(?<t>.+?)[\s._-]+(?<s>(?:19|20)\d{2})[\s._-](?:0[1-9]|1[0-2])[\s._-](?:0[1-9]|[12]\d|3[01])(?!\d)", Opt);

    // Titre Episode 12, Titre EP12, Titre E12
    private static readonly Regex EpisodeOnly = new(@"^(?<t>.*?)(?<![a-z0-9])(?:(?:[ée]pisode|ep)[\s._-]*|e)(?<e>\d{1,4})(?:v\d)?(?![a-z0-9])", Opt);

    // Titre - 12 [1080p]
    private static readonly Regex Absolute = new(@"^(?<t>.+?)\s+-\s+(?<e>\d{2,4})(?:v\d)?(?=\s*(?:$|[\[(]|vostfr|vost|vf|multi|\d{3,4}p|end|fin))", Opt);

    // Titre 1100 VOSTFR
    private static readonly Regex AbsoluteVostfr = new(@"^(?<t>.+?)[\s._]+(?<e>\d{3,4})[\s._]+vostfr(?![a-z])", Opt);

    // 01.mkv, "01 - Pilote.mkv" (seulement dans un dossier de saison)
    private static readonly Regex BareNumber = new(@"^(?<e>\d{1,4})(?:v\d)?(?:[\s._-].*)?$", Opt);

    // "Titre S01", "Titre Saison 1", "Saison 1"
    private static readonly Regex FolderSeason = new(@"^(?<t>.*?)(?<![a-z0-9])(?:S|(?:saison|season)[\s._-]*)(?<s>\d{1,2})(?![a-z0-9])", Opt);

    // "Titre 2nd Season"
    private static readonly Regex OrdinalSeason = new(@"^(?<t>.+?)\s+(?<s>\d)(?:st|nd|rd|th)\s+season$", Opt);

    private static readonly Regex Year = new(@"(?<=[\s._(\[-])(?<y>(?:19|20)\d{2})(?=[\s._)\]-]|$)", Opt);

    private static readonly Regex Tag = new(@"(?<![a-z0-9])(?:\d{3,4}p|4k|uhd|blu-?ray|bdrip|brrip|dvdrip|web-?dl|web-?rip|web(?=[\s._-]*(?:x26|h[\s._]?26|\d{3,4}p))|hdtv|hdrip|hdlight|remux|x26[45]|h[\s._]?26[45]|hevc|av1|multi|vostfr|vost|truefrench|subfrench|vff|vfq|vfi|vf2|vf|french(?=[\s._-]*(?:$|\d{3,4}p|blu|web|hd|dvd|bd|x26|h[\s._]?26)))(?![a-z0-9])", Opt);

    private static readonly Regex Spaces = new(@"\s{2,}", Opt);

    private static readonly Regex ProviderId = new(@"[\[{](?:tmdb|tvdb|imdb|anidb|anilist)[^\]}]*[\]}]", Opt);

    /// <param name="stem">Nom du fichier sans extension.</param>
    /// <param name="parents">Dossiers parents, du plus proche au plus éloigné, sans le dossier surveillé.</param>
    /// <param name="animeGroups">Équipes de fansub connues.</param>
    public static ParsedName Parse(string stem, IReadOnlyList<string> parents, IReadOnlyCollection<string> animeGroups)
    {
        var name = Prepare(stem);
        var hint = IsAnimeCategory(parents) || ContainsGroup(stem, animeGroups) || parents.Any(p => ContainsGroup(p, animeGroups));

        var group = Group.Match(name);
        var hasGroup = group.Success && group.Length < name.Length;
        if (hasGroup)
        {
            name = name[group.Length..];
        }

        var m = FirstMatch(name, SeasonEpisode, LongForm, Cross, Daily);
        if (m is not null)
        {
            return Episode(m.Groups["t"].Value, Int(m, "s"), parents, hint || hasGroup);
        }

        // Numérotation sans saison. Une année située après le numéro indique plutôt un film ("Episode 4 1977").
        m = EpisodeOnly.Match(name);
        if (m.Success && LastYear(name[m.Length..]) is null)
        {
            return Episode(m.Groups["t"].Value, null, parents, hint || hasGroup);
        }

        m = FirstMatch(name, Absolute, AbsoluteVostfr);
        if (m is not null && !IsYear(Int(m, "e")) && LastYear(name) is null)
        {
            return Episode(m.Groups["t"].Value, null, parents, true);
        }

        if (parents.Count > 0 && BareNumber.IsMatch(name) && FolderSeason.IsMatch(Prepare(parents[0])))
        {
            return Episode(string.Empty, null, parents, hint);
        }

        var movie = Movie(name, hint || hasGroup);
        if (movie.Year is null && parents.Count > 0)
        {
            var folder = StripGroup(Prepare(parents[0]));
            var fromFolder = Movie(folder, hint || hasGroup);
            if (fromFolder.Kind == MediaKind.Movie && (fromFolder.Year is not null || movie.Kind == MediaKind.Unknown))
            {
                return fromFolder;
            }
        }

        return movie;
    }

    /// <summary>Le nom contient une saison, une année ou une étiquette de qualité.</summary>
    public static bool IsInformative(string value)
    {
        var name = StripGroup(Prepare(value));
        return FirstMatch(name, SeasonEpisode, FolderSeason, Tag) is not null || LastYear(name) is not null;
    }

    /// <summary>Clé de comparaison : sans accents, casse ni ponctuation.</summary>
    public static string Normalize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>Sépare "Titre (2005)" en titre et année.</summary>
    public static (string Title, int? Year) SplitYear(string value)
    {
        value = ProviderId.Replace(value, string.Empty).Trim();
        var matches = Year.Matches(value);
        if (matches.Count > 0)
        {
            var last = matches[^1];
            var rest = value[(last.Index + last.Length)..].Trim(' ', '.', '-', ')', ']');
            var title = Clean(value[..last.Index]);
            if (rest.Length == 0 && title.Length > 0 && IsYear(Int(last, "y")))
            {
                return (title, Int(last, "y"));
            }
        }

        return (Clean(value), null);
    }

    private static ParsedName Episode(string rawTitle, int? season, IReadOnlyList<string> parents, bool anime)
    {
        var (title, year) = SplitYear(rawTitle);
        ExtractSeason(ref title, ref season);

        // Le titre ou la saison manque dans le fichier : on regarde les dossiers parents.
        for (var i = 0; i < parents.Count && title.Length == 0; i++)
        {
            var folder = StripGroup(Prepare(parents[i]));
            var fs = FolderSeason.Match(folder);
            if (fs.Success)
            {
                season ??= Int(fs, "s");
                (title, year) = SplitYear(fs.Groups["t"].Value);
            }
            else
            {
                var tag = Tag.Match(folder);
                (title, year) = SplitYear(tag.Success ? folder[..tag.Index] : folder);
            }
        }

        if (season is null && parents.Count > 0)
        {
            var fs = FolderSeason.Match(Prepare(parents[0]));
            if (fs.Success)
            {
                season = Int(fs, "s");
            }
        }

        return title.Length == 0
            ? new ParsedName(MediaKind.Unknown, string.Empty, null, 0, anime)
            : new ParsedName(MediaKind.Episode, title, year, season ?? 1, anime);
    }

    private static void ExtractSeason(ref string title, ref int? season)
    {
        if (season is not null)
        {
            return;
        }

        var m = OrdinalSeason.Match(title);
        if (!m.Success)
        {
            m = FolderSeason.Match(title);
            if (!m.Success || m.Length != title.Length)
            {
                return;
            }
        }

        season = Int(m, "s");
        title = Clean(m.Groups["t"].Value);
    }

    private static ParsedName Movie(string name, bool anime)
    {
        var tag = Tag.Match(name);
        var head = tag.Success ? name[..tag.Index] : name;
        var year = LastYear(head) ?? LastYear(name);
        var cut = Math.Min(head.Length, year?.Index ?? int.MaxValue);
        var title = Clean(name[..cut]);

        // Sans année ni étiquette de qualité, rien ne prouve que c'est un film.
        var known = title.Length > 0 && (year is not null || tag.Success);
        return new ParsedName(known ? MediaKind.Movie : MediaKind.Unknown, title, year is null ? null : Int(year, "y"), 0, anime);
    }

    private static Match? LastYear(string value)
    {
        Match? found = null;
        foreach (Match m in Year.Matches(value))
        {
            if (IsYear(Int(m, "y")))
            {
                found = m;
            }
        }

        return found;
    }

    private static bool IsYear(int value) => value >= 1900 && value <= DateTime.UtcNow.Year + 1;

    private static int Int(Match m, string group) => int.Parse(m.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static Match? FirstMatch(string value, params Regex[] patterns)
        => patterns.Select(p => p.Match(value)).FirstOrDefault(m => m.Success);

    private static string Prepare(string value) => SiteTag.Replace(value.Replace('_', ' ').Trim(), string.Empty);

    private static string StripGroup(string value)
    {
        var m = Group.Match(value);
        return m.Success && m.Length < value.Length ? value[m.Length..] : value;
    }

    private static string Clean(string value)
    {
        // "Mr. Robot" garde son point, "Mr.Robot" devient "Mr Robot".
        if (!value.Trim().Contains(' '))
        {
            value = value.Replace('.', ' ');
        }

        return Spaces.Replace(value, " ").Trim(' ', '.', '-', '(', '[', ')', ']');
    }

    private static bool IsAnimeCategory(IReadOnlyList<string> parents)
        => parents.Any(p => Normalize(p) is "anime" or "animes" or "manga" or "mangas" or "japanimation");

    private static bool ContainsGroup(string value, IReadOnlyCollection<string> groups)
        => groups.Any(g => Regex.IsMatch(value, @"(?:^\[|-)" + Regex.Escape(g) + @"(?:\]|\)|$|[\s.(\[])", Opt));
}
