using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Extensions;

namespace Jellyfin.Plugin.NativeLanguage;

/// <summary>
/// An alternative title as TMDb lists it.
/// </summary>
/// <param name="Country">ISO 3166-1 country code.</param>
/// <param name="Title">The title.</param>
/// <param name="Type">TMDb's free-text label, e.g. <c>romaji</c>; often empty.</param>
public record AlternativeTitle(string Country, string Title, string Type);

/// <summary>
/// Finds the romanized original title among TMDb's alternative titles.
/// </summary>
public static class RomanizedTitle
{
    // How closely an unlabelled title must match the transliterated original title.
    private const double MinSimilarity = 0.8;

    // Labels are free text: "romaji", "Transliteration", "Revised Romanization of Korean", "Pinyin", "Latin translation"...
    private static readonly Regex _romanizedLabel = new(
        "roman|romaji|rōmaji|translit|pinyin|latin|hepburn|jyutping|yale|reischauer|wade",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Romanized, but not the plain title of the movie or series itself.
    private static readonly Regex _otherLabel = new(
        @"abbrev|initial|acronym|short|working|season|\b(ova|oad|ona|special|part)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Where a title in the language comes from; titles from elsewhere follow other spelling rules.
    private static readonly Dictionary<string, string[]> _countries = new(StringComparer.Ordinal)
    {
        ["ko"] = new[] { "KR", "KP" },
        ["ja"] = new[] { "JP" },
        ["zh"] = new[] { "CN", "TW", "HK", "SG", "MO" },
        ["cn"] = new[] { "HK", "MO", "CN" },
        ["ru"] = new[] { "RU", "SU" },
        ["fa"] = new[] { "IR" },
        ["he"] = new[] { "IL" },
        ["el"] = new[] { "GR", "CY" },
        ["th"] = new[] { "TH" },
        ["uk"] = new[] { "UA" },
        ["hi"] = new[] { "IN" }
    };

    /// <summary>
    /// Checks whether a title has letters that are not Latin.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <returns>True for e.g. Korean or Cyrillic titles.</returns>
    public static bool IsOtherScript(string? title) =>
        !string.IsNullOrEmpty(title) && title.EnumerateRunes().Any(r => Rune.IsLetter(r) && !IsLatin(r));

    /// <summary>
    /// Picks the romanized original title.
    /// </summary>
    /// <param name="originalTitle">The title in its own script.</param>
    /// <param name="language">TMDb's original language.</param>
    /// <param name="originCountries">The countries TMDb says the title is from.</param>
    /// <param name="titles">TMDb's alternative titles.</param>
    /// <returns>The title, or an empty string when there is none to trust.</returns>
    public static string Pick(
        string originalTitle,
        string language,
        IReadOnlyCollection<string> originCountries,
        IReadOnlyCollection<AlternativeTitle> titles)
    {
        // The countries that speak the language, the title's own country first; for other languages just its own.
        var countries = _countries.TryGetValue(language, out var known)
            ? originCountries.Where(known.Contains).Concat(known).Distinct().ToList()
            : originCountries.ToList();

        var candidates = titles
            .Where(t => countries.Contains(t.Country)
                && t.Title.Any(char.IsLetter)
                && !IsOtherScript(t.Title)
                && !_otherLabel.IsMatch(t.Type))
            .OrderBy(t => countries.IndexOf(t.Country))
            .ToList();

        var labelled = candidates.FirstOrDefault(t => _romanizedLabel.IsMatch(t.Type));
        if (labelled is not null)
        {
            return labelled.Title.Trim();
        }

        // Unlabelled Latin titles are often English ones, so they must sound like the original. Transliteration
        // is only good enough for this check: it reads Japanese as Chinese and leaves out Persian vowels.
        var expected = Simplify(originalTitle.Transliterated());
        return candidates
            .Where(t => t.Type.Length == 0)
            .Select(t => (Title: t.Title.Trim(), Score: Similarity(Simplify(t.Title), expected)))
            .Where(t => t.Score >= MinSimilarity)
            .OrderByDescending(t => t.Score)
            .Select(t => t.Title)
            .FirstOrDefault() ?? string.Empty;
    }

    private static bool IsLatin(Rune rune) =>
        rune.Value < 0x0300 || rune.Value is (>= 0x1E00 and <= 0x1EFF) or (>= 0x2C60 and <= 0x2C7F) or (>= 0xA720 and <= 0xA7FF);

    private static string Simplify(string text)
    {
        var result = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.ModifierLetter)
            {
                result.Append(char.ToLowerInvariant(c));
            }
        }

        return result.ToString();
    }

    // 1 for equal texts, 0 for entirely different ones (Levenshtein distance relative to the longest).
    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var replaced = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(replaced, Math.Min(previous[j], current[j - 1]) + 1);
            }

            previous = current;
        }

        return 1.0 - ((double)previous[b.Length] / Math.Max(a.Length, b.Length));
    }
}
