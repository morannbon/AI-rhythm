namespace AIrhythm.BasicPlugin;

// Plugin-owned literal patterns only. No user rules, broadcast content, matches or
// scores are retained. Do not change the process-wide Regex.CacheSize in the host.
internal static class FixedRegex
{
    private readonly record struct Key(string Pattern, RegexOptions Options, string Culture);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Key, Regex> Patterns = new();
    private static readonly object Gate = new();

    private static Regex Get(string pattern, RegexOptions options)
    {
        var culture = (options & RegexOptions.CultureInvariant) != 0
            ? string.Empty : System.Globalization.CultureInfo.CurrentCulture.Name;
        var key = new Key(pattern, options, culture);
        if (Patterns.TryGetValue(key, out var cached)) return cached;
        lock (Gate)
        {
            if (Patterns.TryGetValue(key, out cached)) return cached;
            var instance = new Regex(pattern, options);
            if (Patterns.Count < 256) Patterns.TryAdd(key, instance);
            return instance;
        }
    }

    internal static bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).IsMatch(input);
    internal static Match Match(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).Match(input);
    internal static MatchCollection Matches(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).Matches(input);
    internal static string Replace(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).Replace(input, replacement);
    internal static string Replace(string input, string pattern, MatchEvaluator evaluator, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).Replace(input, evaluator);
    internal static string[] Split(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Get(pattern, options).Split(input);
}
