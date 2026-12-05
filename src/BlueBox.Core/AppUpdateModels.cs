using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed record AppUpdatePackage(
    [property: JsonPropertyName("fileName"), JsonRequired] string FileName,
    [property: JsonPropertyName("url"), JsonRequired] string Url,
    [property: JsonPropertyName("size"), JsonRequired] long Size,
    [property: JsonPropertyName("sha256"), JsonRequired] string Sha256);

public enum AppUpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    PrereleaseIgnored,
    Failed,
}

public sealed record AppUpdateCheckResult(
    AppUpdateCheckStatus Status,
    string CurrentVersion,
    AppUpdateManifest? Manifest,
    AppUpdatePackage? SelectedPackage,
    string? SourceName,
    string Message);

public sealed record AppUpdateProgress(string Stage, long Current, long Total);

public sealed class AppSemanticVersion : IComparable<AppSemanticVersion>
{
    private static readonly Regex Syntax = new(
        @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private readonly string _text;
    private readonly string[] _core;
    private readonly string[] _prerelease;

    private AppSemanticVersion(string text, string[] core, string[] prerelease)
    {
        _text = text;
        _core = core;
        _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length > 0;

    public static AppSemanticVersion Parse(string? value) => TryParse(value, out var result)
        ? result
        : throw new FormatException("版本必须符合 SemVer 格式。");

    public static bool TryParse(string? value, [NotNullWhen(true)] out AppSemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrEmpty(value))
            return false;
        Match match = Syntax.Match(value);
        if (!match.Success)
            return false;
        string[] prerelease = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        if (prerelease.Any(identifier => identifier.Length > 1 && identifier[0] == '0' && IsNumeric(identifier)))
            return false;
        version = new(value, [match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value], prerelease);
        return true;
    }

    public int CompareTo(AppSemanticVersion? other)
    {
        if (other is null)
            return 1;
        for (int i = 0; i < _core.Length; i++)
        {
            int result = CompareNumeric(_core[i], other._core[i]);
            if (result != 0)
                return result;
        }
        if (IsPrerelease != other.IsPrerelease)
            return IsPrerelease ? -1 : 1;
        for (int i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            string left = _prerelease[i];
            string right = other._prerelease[i];
            bool leftIsNumeric = IsNumeric(left);
            bool rightIsNumeric = IsNumeric(right);
            int comparison = (leftIsNumeric, rightIsNumeric) switch
            {
                (true, false) => -1,
                (false, true) => 1,
                (true, true) => CompareNumeric(left, right),
                _ => string.CompareOrdinal(left, right),
            };
            if (comparison != 0)
                return comparison;
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    public override string ToString() => _text;

    private static bool IsNumeric(string value) => value.All(char.IsAsciiDigit);

    private static int CompareNumeric(string left, string right) => left.Length == right.Length
        ? string.CompareOrdinal(left, right)
        : left.Length.CompareTo(right.Length);
}
