using System.Text.RegularExpressions;

namespace MuseDesktop.Core;

/// <summary>
/// The diagnostic log's secret scrubber (v2.6.1).
/// Every log line passes through <see cref="Scrub"/> before it reaches
/// the file. The scrubber redacts common secret shapes.
/// It keeps normal text readable.
/// Plain words stay. File paths stay. Error messages stay.
/// Pure: the same input always gives the same output.
/// The class holds no state and does no I/O.
/// </summary>
public static class LogScrubber
{
    /// <summary>The marker that replaces each secret.</summary>
    public const string Redacted = "[redacted]";

    private const RegexOptions Opts = RegexOptions.Compiled | RegexOptions.IgnoreCase;

    // An Authorization header with a scheme word: keep the header and
    // the scheme, drop the credential.
    private static readonly Regex AuthorizationWithScheme = new(
        @"(\bAuthorization\s*:\s*(?:Bearer|Basic|Digest)\s+)\S+", Opts);

    // An Authorization header with a bare value. The lookahead keeps
    // this rule from eating the scheme word the rule above preserved.
    private static readonly Regex AuthorizationBare = new(
        @"(\bAuthorization\s*:\s*)(?!Bearer\b|Basic\b|Digest\b)\S+", Opts);

    // A Bearer token anywhere in the text, not only in a header.
    private static readonly Regex BearerToken = new(
        @"(\bBearer\s+)[A-Za-z0-9\-._~+/=]+", Opts);

    // A Cookie or Set-Cookie header: the value runs to the end of the
    // line, and the whole value is a secret.
    private static readonly Regex CookieHeader = new(
        @"(\b(?:Set-)?Cookie\s*:\s*).+", Opts);

    // A key-value pair whose key names a secret. The key may carry a
    // prefix (my_token, X-Amz-Security-Token) and may be quoted, as in
    // JSON. The separator may be = or :. The value may be quoted.
    private static readonly Regex SecretKeyValue = new(
        @"(?<key>""?[A-Za-z0-9_.\-]*?(?:api[-_]?key|access[-_]?token|auth[-_]?token|session[-_]?token|refresh[-_]?token|client[-_]?secret|private[-_]?key|password|passwd|secret|token|cookie|signature|credentials?)""?)" +
        @"(?<sep>\s*[:=]\s*)" +
        @"(?<val>""[^""]*""|'[^']*'|[^\s,;&""']+)", Opts);

    // Token-like parameters in a query string. This rule runs only in
    // query context (after ? or &), so plain log text like code=200
    // keeps its value. It covers short names the key-value rule does
    // not: key, sig, auth, code.
    private static readonly Regex QuerySecret = new(
        @"([?&](?:api[-_]?key|access[-_]?token|auth[-_]?token|session[-_]?token|token|secret|password|signature|sig|key|auth|code|jwt)=)[^&\s#""']+", Opts);

    // A JSON web token: three base64url parts, and the first part
    // always starts with eyJ.
    private static readonly Regex JsonWebToken = new(
        @"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\b", Opts);

    // Well-known token prefixes (the same shapes SEAN's aitools
    // find-secrets tool scans for, plus the common API key forms).
    private static readonly Regex KnownTokenPrefix = new(
        @"\b(?:AKIA[0-9A-Z]{16}|ghp_[A-Za-z0-9]{36,}|gho_[A-Za-z0-9]{36,}|ghs_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_\-]{16,}|xox[baprs]-[A-Za-z0-9\-]{10,})\b", Opts);

    // The header line of a PEM private key block.
    private static readonly Regex PrivateKeyHeader = new(
        @"-----BEGIN [A-Z ]*?PRIVATE KEY-----", Opts);

    // Long opaque runs. The evaluator decides: a run is a secret only
    // when it mixes lower case, upper case, and digits. Pure hex runs
    // stay — the app logs SHA-256 hashes on purpose, and a GUID is hex
    // with dashes. Dots and slashes are outside both charsets, so file
    // paths and version numbers never match.
    private static readonly Regex Base64UrlRun = new(@"[A-Za-z0-9_\-]{32,}", Opts);
    private static readonly Regex Base64Run = new(@"[A-Za-z0-9+/]{32,}={0,2}", Opts);

    /// <summary>
    /// Return the text with each secret shape replaced by
    /// <see cref="Redacted"/>. Text with no secret shape returns
    /// unchanged.
    /// </summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var clean = PrivateKeyHeader.Replace(text, Redacted);
        clean = AuthorizationWithScheme.Replace(clean, "$1" + Redacted);
        clean = AuthorizationBare.Replace(clean, "$1" + Redacted);
        clean = BearerToken.Replace(clean, "$1" + Redacted);
        clean = CookieHeader.Replace(clean, "$1" + Redacted);
        clean = SecretKeyValue.Replace(clean, m =>
            m.Groups["key"].Value + m.Groups["sep"].Value + Redacted);
        clean = QuerySecret.Replace(clean, "$1" + Redacted);
        clean = JsonWebToken.Replace(clean, Redacted);
        clean = KnownTokenPrefix.Replace(clean, Redacted);
        clean = Base64UrlRun.Replace(clean, m => RedactIfOpaque(m.Value));
        clean = Base64Run.Replace(clean, m =>
            m.Value.Contains('+') || m.Value.Contains('/') || m.Value.EndsWith('=')
                ? RedactIfOpaque(m.Value)
                : m.Value);
        return clean;
    }

    private static string RedactIfOpaque(string value)
    {
        var core = value.TrimEnd('=');
        var stripped = core.Replace("-", "").Replace("_", "");
        var isHex = stripped.Length > 0;
        foreach (var c in stripped)
        {
            if (!Uri.IsHexDigit(c)) { isHex = false; break; }
        }
        if (isHex)
            return value;
        var hasLower = false;
        var hasUpper = false;
        var hasDigit = false;
        foreach (var c in core)
        {
            if (char.IsLower(c)) hasLower = true;
            else if (char.IsUpper(c)) hasUpper = true;
            else if (char.IsDigit(c)) hasDigit = true;
        }
        return hasLower && hasUpper && hasDigit ? Redacted : value;
    }
}
