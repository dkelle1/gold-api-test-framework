namespace ApiTestFramework.Core.Configuration;

/// <summary>
/// Compares service versions such as "2", "2.1", "2.10.3" or "2024.06-rc1": dot/dash separated segments,
/// numeric segments compared as numbers, missing segments treated as 0, anything else compared as text.
/// </summary>
public static class ServiceVersion
{
    private static readonly char[] Separators = { '.', '-', '+', '_' };

    public static int Compare(string? left, string? right)
    {
        var a = Split(left);
        var b = Split(right);

        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : "0";
            var y = i < b.Length ? b[i] : "0";

            var result = long.TryParse(x, out var nx) && long.TryParse(y, out var ny)
                ? nx.CompareTo(ny)
                : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            if (result != 0)
                return result < 0 ? -1 : 1;
        }

        return 0;
    }

    /// <summary>True when <paramref name="version"/> lies within the inclusive range; null bounds are open.</summary>
    public static bool IsInRange(string version, string? minVersion, string? maxVersion) =>
        (string.IsNullOrWhiteSpace(minVersion) || Compare(version, minVersion) >= 0) &&
        (string.IsNullOrWhiteSpace(maxVersion) || Compare(version, maxVersion) <= 0);

    private static string[] Split(string? version) =>
        (version ?? string.Empty).Trim().TrimStart('v', 'V')
        .Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
