namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmRecommendationEngine
{
    // An observation is a distinct title spelling, never a broadcast count.
    // Leaving one spelling out must still expose both boundaries of the work.
    internal readonly record struct BoundaryProof(string Root, int Samples, int Confirmed, int Episode = 0, int Season = 0, bool Direct = false)
    {
        // The lookup key is not proof that two different raw names are interchangeable.
        internal int PositionMask { get; init; }
        internal string? LiteralTitle { get; init; }
        // Keep observed completeness independent of how the local parser labelled this airing.
        internal bool CompleteTitle { get; init; }
        internal bool RequiresExactMatch => CompleteTitle || Direct;
        internal bool Validated => Samples >= 3 && Confirmed == Samples;
        internal double Reliability => Direct || Samples < 3 ? 1d : (Confirmed + 1d) / (Samples + 2d);
    }

    private static BoundaryProof ValidateBoundary(string root, IEnumerable<string> uniqueNames)
    {
        var left = new Dictionary<string, int>(StringComparer.Ordinal);
        var right = new Dictionary<string, int>(StringComparer.Ordinal);
        int count = 0;
        foreach (var name in uniqueNames)
        {
            int offset = name.IndexOf(root, StringComparison.Ordinal);
            if (offset < 0 || name.LastIndexOf(root, StringComparison.Ordinal) != offset) continue;
            var prefix = name[..offset];
            var suffix = name[(offset + root.Length)..];
            left[prefix] = left.GetValueOrDefault(prefix) + 1;
            right[suffix] = right.GetValueOrDefault(suffix) + 1;
            count++;
        }
        if (count < 3) return new(root, count, 0);
        // A failed holdout leaves a single non-empty constant on at least one side.
        // Identify those outliers once, without rescanning the group per example.
        static string? Constant(Dictionary<string, int> sides, int total)
        {
            foreach (var pair in sides)
                if (pair.Key.Length > 0 && pair.Value >= total - 1) return pair.Key;
            return null;
        }
        var l = Constant(left, count);
        var r = Constant(right, count);
        if ((l != null && left[l] == count) || (r != null && right[r] == count))
            return new(root, count, 0);
        int confirmed = count;
        if (l != null || r != null)
        {
            foreach (var name in uniqueNames)
            {
                int i = name.IndexOf(root, StringComparison.Ordinal);
                if (i < 0 || name.LastIndexOf(root, StringComparison.Ordinal) != i) continue;
                if ((l != null && name[..i] != l) || (r != null && name[(i + root.Length)..] != r))
                    confirmed--;
            }
        }
        return new(root, count, confirmed);
    }

    private readonly record struct EpisodeSample(string Stem, int Number, int Season, bool CanSplit);
    private static readonly AIrhythmTitleTransformCache<string, EpisodeSample> EpisodeSamples = new();
    private static EpisodeSample ReadEpisodeSample(string title)
        => EpisodeSamples.GetOrAdd(title, title.Length, static raw =>
        {
            if (raw.Length > 384 || !HasRecoverySyntax(raw)) return default;
            var text = AIrhythmDataState.RecoveryText(raw);
            var match = Regex.Match(text, AIrhythmDataState.RecoveryEpisodeMarkerPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!AIrhythmDataState.TrySingleEpisodeMarker(text, match, out var number)
                || !TryRecoverySeasonNumber(raw, out var season)
                || BroadcastForm(raw) is "film" or "promotion"
                || FixedRegex.IsMatch(text, @"字幕|吹替|吹き替|\[\s*(?:吹|二)\s*\]")
                || IsNumberedCompetition(text)) return default;
            // Locate the marker without using compatibility-normalized offsets in the original.
            var markerInput = Regex.Replace(raw, "[０-９]", m => ((char)(m.Value[0] - '０' + '0')).ToString());
            var marker = Regex.Match(markerInput, AIrhythmDataState.RecoveryEpisodeMarkerPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!marker.Success || !int.TryParse(marker.Groups["number"].Value, out var parsed)
                || parsed != number) return default;
            var original = raw[..marker.Index].Trim();
            var stem = StripNonIdentityBroadcastAnnotations(original).Trim();
            if (!original.Contains(stem, StringComparison.Ordinal)) stem = original;
            // A complete stem needs no internal delimiter or variant spelling.
            // Only a verified literal work can teach a whole-title boundary.
            if (stem.Count(char.IsLetterOrDigit) < 3 || LooksLikeBroadcastContainerLabel(stem)) return default;
            var split = season == 0 && stem.Length >= 5 && IdentifyEdition(raw) is null
                && !EditionInTail.IsMatch(text) && !ExtractTitleSpans(stem).ProjectOnly;
            return new EpisodeSample(stem, number, season, split);
        });

    // Updated alongside the recording spelling index under FamilyGate.
    // Several raw titles can contribute to one episode or one spelling.
    private sealed class EpisodeCorpus
    {
        private readonly SpanIndex stems = new();
        // Every episode contributes once, irrespective of channel, copy count or subtitles.
        private readonly Dictionary<(string Stem, int Season), Dictionary<int, int>> complete = new();
        private readonly Dictionary<string, EpisodeSample> samples = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> references = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<int, int>> numbers = new(StringComparer.Ordinal);

        internal void Change(string raw, int delta)
        {
            EpisodeSample sample;
            if (delta > 0)
            {
                sample = ReadEpisodeSample(raw);
                if (sample.Number == 0) return;
                samples.Add(raw, sample);
            }
            else if (!samples.Remove(raw, out sample)) return;

            static void Vote<TKey>(Dictionary<TKey, Dictionary<int, int>> map, TKey key,
                int episode, int change) where TKey : notnull
            {
                if (!map.TryGetValue(key, out var counts)) map[key] = counts = new();
                int votes = counts.GetValueOrDefault(episode) + change;
                if (votes == 0) counts.Remove(episode); else counts[episode] = votes;
                if (counts.Count == 0) map.Remove(key);
            }
            Vote(complete, (sample.Stem, sample.Season), sample.Number, delta);
            if (!sample.CanSplit) return;
            var before = references.GetValueOrDefault(sample.Stem);
            if (before == 0) stems.Change(sample.Stem, 1);
            foreach (var part in stems.Rows[sample.Stem].Parts)
                Vote(numbers, part, sample.Number, delta);
            if (before + delta == 0)
            {
                references.Remove(sample.Stem);
                stems.Change(sample.Stem, -1);
            }
            else references[sample.Stem] = before + delta;
        }

        internal void Project(BoundaryModel model)
        {
            model.Learn(stems, model.Episodes, numbers);
            foreach (var (key, episodes) in complete)
            {
                if (episodes.Count < 3) continue;
                // Leaving out any one episode still leaves two independent witnesses.
                var work = LocalWorkIdentityKey(key.Stem, preserveTrailingNumericDetail: true);
                if (work.Length < 3) continue;
                if (key.Season == 0 && !ProtectedEditionKey(work) && !EditionInTail.IsMatch(key.Stem))
                    model.RecordedNumbers[key] = episodes.Keys.ToHashSet();
                model.Whole[key] = new BoundaryProof(work, episodes.Count, episodes.Count,
                    Season: key.Season, Direct: true) { LiteralTitle = key.Stem, CompleteTitle = true };
            }
        }
    }

    // Positions are offsets in the source string. Never rewrite a title to classify it.
    private const string ScopeOpeners = "「『【（(〈《“";
    private readonly record struct TitleScope(int Open, int Close, bool Secondary);
    private static readonly AIrhythmTitleTransformCache<string, TitleScope[]> TitleScopeCache = new();
    private static TitleScope[] TitleScopes(string raw)
        => TitleScopeCache.GetOrAdd(raw, raw.Length, static text =>
        {
            const string opens = ScopeOpeners;
            const string closes = "」』】）)〉》”";
            List<TitleScope>? ranges = null;
            var depth = 0;
            int start = -1;
            Span<char> stack = stackalloc char[32];
            for (int i = 0; i < text.Length; i++)
            {
                int index = opens.IndexOf(text[i]);
                if (index >= 0)
                {
                    if (depth == stack.Length) break;
                    if (depth == 0) start = i;
                    stack[depth++] = closes[index];
                }
                else if (depth > 0 && text[i] == stack[depth-1] && --depth == 0)
                {
                    var prefix = StripNonIdentityBroadcastAnnotations(text[..start]).Trim();
                    bool secondary = prefix.Any(char.IsLetterOrDigit)
                        && (prefix.Contains('×') || !TryResolveQuotedBroadcastPrefix(prefix, out _, out _));
                    (ranges ??= new()).Add(new(start, i, secondary));
                }
            }
            return ranges?.ToArray() ?? Array.Empty<TitleScope>();
        });

    // Train on independently identified programme slots. A single title contributes
    // at most once per delimiter pair, even across channels and repeated listings.
    internal sealed class QuoteRoleModel
    {
        private readonly Dictionary<char, HashSet<string>> frames = new();
        private readonly Dictionary<char, HashSet<string>> continuations = new();
        private readonly Dictionary<char, HashSet<string>> headlines = new();
        internal string Signature { get; private set; } = "";
        internal bool HasFrames => headlines.Count != 0;
        private static void Vote(Dictionary<char, HashSet<string>> map, char pair, string name)
        {
            if (!map.TryGetValue(pair, out var names)) map[pair] = names = new(StringComparer.Ordinal);
            names.Add(name);
        }

        internal static QuoteRoleModel Learn(IEnumerable<string> titles)
        {
            var model = new QuoteRoleModel();
            foreach (var raw in titles)
            {
                if (string.IsNullOrEmpty(raw) || raw.Length > 384 || raw.IndexOfAny(QuoteOpeners) < 0) continue;
                var ranges = TitleScopes(raw);
                if (ranges.Length != 1) continue;
                var span = ranges[0];
                var prefix = StripNonIdentityBroadcastAnnotations(raw[..span.Open]).Trim();
                if (!TryResolveQuotedBroadcastPrefix(prefix, out _, out _)) continue;
                var core = raw[(span.Open + 1)..span.Close];
                if (core.Count(char.IsLetterOrDigit) < 2) continue;
                var family = CompactIdentity(core.Normalize(NormalizationForm.FormKC));
                var tail = StripNonIdentityBroadcastAnnotations(raw[(span.Close + 1)..]).Trim();
                char pair = raw[span.Open];
                bool divider = tail.Length > 0 && IsHeadlineDivider(tail, 0) && tail.Count(char.IsLetterOrDigit) >= 2;
                if (divider) Vote(model.headlines, pair, family);
                Vote(divider || tail.Length == 0 ? model.frames : model.continuations, pair, family);
            }
            // Include the full decision state, including withheld-family exceptions.
            var fingerprint = new StringBuilder();
            foreach (var map in new[] { model.frames, model.continuations, model.headlines })
            {
                fingerprint.Append('|');
                foreach (var (pair, names) in map.OrderBy(x => x.Key))
                {
                    fingerprint.Append(pair);
                    foreach (var name in names.Order(StringComparer.Ordinal))
                        fingerprint.Append(name.Length).Append(':').Append(name);
                }
            }
            model.Signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString())));
            return model;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TvAirRecordingHistoryDto[], string[]> RecordedExamples = new();
        internal static IEnumerable<string> RecordingTitles(IReadOnlyList<TvAirRecordingHistoryDto> history)
        {
            static string[] SelectExamples(IEnumerable<TvAirRecordingHistoryDto> rows)
                => rows.Where(AIrhythmDataState.IsUsefulHistory).Select(x => x.ProgramTitle ?? string.Empty)
                    .Where(x => x.IndexOfAny(QuoteOpeners) >= 0).Distinct(StringComparer.Ordinal).ToArray();
            return history is TvAirRecordingHistoryDto[] view && AIrhythmDataState.IsCurrentAdmittedView(view)
                ? RecordedExamples.GetValue(view, data => SelectExamples(data)) : SelectExamples(history);
        }

        private static readonly char[] QuoteOpeners = ScopeOpeners.ToCharArray();
        internal string? Head(string raw)
        {
            if (frames.Count == 0 || string.IsNullOrEmpty(raw) || raw.Length > 384
                || raw.IndexOfAny(QuoteOpeners) < 0) return null;
            var ranges = TitleScopes(raw);
            if (ranges.Length == 0) return null;
            var span = ranges[0];
            var pair = raw[span.Open];
            if (!frames.TryGetValue(pair, out var names) || !headlines.TryGetValue(pair, out var marked)
                || span.Close + 1 >= raw.Length || !IsHeadlineDivider(raw, span.Close + 1)
                || !string.IsNullOrWhiteSpace(StripNonIdentityBroadcastAnnotations(raw[..span.Open]))) return null;
            var body = raw[(span.Open + 1)..span.Close];
            var tail = raw[(span.Close + 2)..];
            if (tail.AsSpan().IndexOfAny('「', '『') >= 0 || body.Count(char.IsLetterOrDigit) < 2 || tail.Count(char.IsLetterOrDigit) < 2
                || HasRecoverySyntax(raw) || IdentifyEdition(raw) is not null
                || EditionInTail.IsMatch(tail.Normalize(NormalizationForm.FormKC))) return null;
            var family = CompactIdentity(body.Normalize(NormalizationForm.FormKC));
            int positive = names.Count - (names.Contains(family) ? 1 : 0);
            int support = marked.Count - (marked.Contains(family) ? 1 : 0);
            continuations.TryGetValue(pair, out var contrary);
            int negative = contrary?.Count ?? 0;
            if (contrary?.Contains(family) == true || positive < 3 || support < 2 || positive <= negative + 1) return null;
            return body;
        }
    }

    private static bool SecondaryPosition(TitleScope[] scopes, int offset)
    {
        foreach (var range in scopes)
            if (range.Secondary && offset >= range.Open && offset <= range.Close) return true;
        return false;
    }

    private static bool SecondaryWork(string text, string work)
    {
        if (work.Length == 0) return false;
        foreach (var range in TitleScopes(text))
        {
            if (!range.Secondary) continue;
            var inside = text[(range.Open + 1)..range.Close];
            if (LocalWorkIdentityKey(inside).Contains(work, StringComparison.Ordinal)
                && !LocalWorkIdentityKey(text[..range.Open]).Contains(work, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // A common prefix ending inside an actual bracket pair has not reached a
    // complete title boundary. Roll back to the opening offset in every witness.
    private static string CompleteLiteral(string common, IEnumerable<string> names)
    {
        int length = common.Length;
        foreach (var name in names)
        {
            int start = name.IndexOf(common, StringComparison.Ordinal);
            if (start < 0) return "";
            foreach (var range in TitleScopes(name))
                if (range.Open >= start && range.Open < start + length && range.Close >= start + length)
                    length = range.Open - start;
        }
        return common[..length].TrimEnd();
    }

    // Context is measured on the original spelling. Metadata can precede a
    // headline without becoming a competing programme. Never edit the witness.
    private const int HeadPosition = 1, TailPosition = 2, FramedPosition = 4, EmbeddedPosition = 8;
    private static int LiteralPosition(string text, int at, int length)
    {
        int end = at + length;
        bool head = at == 0 || string.IsNullOrWhiteSpace(StripNonIdentityBroadcastAnnotations(text[..at]));
        bool tail = end == text.Length || string.IsNullOrWhiteSpace(StripNonIdentityBroadcastAnnotations(text[end..]));
        if (head || tail) return (head ? HeadPosition : 0) | (tail ? TailPosition : 0);
        return Array.IndexOf(BoundaryCharacters, text[at-1]) >= 0
            && Array.IndexOf(BoundaryCharacters, text[end]) >= 0 ? FramedPosition : EmbeddedPosition;
    }

    // No title or programme dictionary. One incidental occurrence cannot grant
    // unrestricted reuse of a word in the body of other programmes.
    private static int LearnPositions(string literal, HashSet<string> names)
    {
        int head = 0, tail = 0, framed = 0, independent = 0;
        foreach (var text in names)
        {
            int at = text.IndexOf(literal, StringComparison.Ordinal);
            if (at < 0) return 0;
            int role = LiteralPosition(text, at, literal.Length);
            if ((role & HeadPosition) != 0) head++;
            if ((role & TailPosition) != 0) tail++;
            if (role == FramedPosition) framed++;
            if (role != EmbeddedPosition) independent++;
        }
        if (independent < 2 || independent * 2 <= names.Count) return 0;
        int mask = 0;
        if (head >= 2) mask |= HeadPosition;
        if (tail >= 2) mask |= TailPosition;
        if (framed >= 2) mask |= FramedPosition;
        // The same literal independently exposed at opposite ends also
        // identifies an interior span when the third spelling demonstrates it.
        if (head > 0 && tail > 0 && independent > framed + 1)
        {
            mask |= HeadPosition | TailPosition;
            if (framed > 0) mask |= FramedPosition;
            if (independent < names.Count) mask |= EmbeddedPosition;
        }
        return mask;
    }

    // Keep singleton postings cheap. A changed title invalidates only its own windows.
    private readonly record struct Window(char A, char B, char C, char D, char E)
    {
        internal static Window At(string s, int i) => new(s[i], s[i+1], s[i+2], s[i+3], s[i+4]);
    }

    private sealed class LiteralCorpus
    {
        private readonly Dictionary<Window, string> first = new();
        private readonly Dictionary<Window, (string Literal, string Root)> competing = new();

        // A fragment that moves between the body and end of several independently
        // headed titles is weak evidence for replacing those titles. Pure suffix
        // families and consistently framed interior families retain their position.
        private static bool HasCompetingHeadlines(string literal, HashSet<string> names)
        {
            var starts = new HashSet<Window>();
            int anchored = 0, tails = 0;
            foreach (var text in names)
            {
                int at = text.IndexOf(literal, StringComparison.Ordinal);
                if (at < 0) continue;
                int role = LiteralPosition(text, at, literal.Length);
                if ((role & HeadPosition) != 0) return false;
                if ((role & TailPosition) != 0) tails++;
                if (at < 5) continue;
                var prefix = StripNonIdentityBroadcastAnnotations(text[..at]).Trim();
                if (prefix.Length < 5 || prefix.Count(char.IsLetterOrDigit) < 5) continue;
                starts.Add(Window.At(prefix, 0));
                anchored++;
            }
            return tails > 0 && tails < names.Count && starts.Count >= 2
                && anchored * 2 > names.Count;
        }
        private readonly Dictionary<Window, HashSet<string>> groups = new();
        private readonly HashSet<Window> dirty = new();
        private readonly Dictionary<Window, (string Literal, BoundaryProof Proof)> learned = new();

        internal void Change(string raw, int delta)
        {
            if (!LiteralSample(raw, out var text, out _)) return;
            var scopes = TitleScopes(text);
            var visited = new HashSet<Window>();
            for (int i = 0; i <= text.Length - 5; i++)
            {
                if (!char.IsLetterOrDigit(text[i]) || SecondaryPosition(scopes, i)) continue;
                var key = Window.At(text, i);
                if (!visited.Add(key)) continue;
                if (delta > 0)
                {
                    if (first.TryAdd(key, raw)) continue;
                    if (!groups.TryGetValue(key, out var members))
                        groups[key] = members = new(StringComparer.Ordinal) { first[key] };
                    members.Add(raw);
                    if (members.Count >= 3) dirty.Add(key);
                }
                else if (groups.TryGetValue(key, out var members))
                {
                    members.Remove(raw);
                    first[key] = members.First();
                    if (members.Count == 1) groups.Remove(key);
                    dirty.Add(key);
                }
                else first.Remove(key);
            }
        }

        // Removing any one spelling must still leave no common attached extension.
        // Count each distinct title once regardless of broadcast frequency.
        private sealed class EdgeVotes
        {
            private readonly Dictionary<char, int> counts = new();
            private int largest;
            internal void Observe(char edge)
            {
                int count = counts.GetValueOrDefault(edge) + 1;
                counts[edge] = count;
                largest = Math.Max(largest, count);
            }
            internal bool Stable(int distinct) => largest < distinct - 1;
        }

        internal void Project(BoundaryModel model)
        {
            foreach (var key in dirty)
            {
                learned.Remove(key);
                competing.Remove(key);
                if (!groups.TryGetValue(key, out var rows) || rows.Count < 3) continue;
                var names = new HashSet<string>(StringComparer.Ordinal);
                var numbers = new HashSet<int>();
                string? common = null;
                var left = new EdgeVotes();
                bool invalid = false;
                foreach (var row in rows)
                {
                    if (!LiteralSample(row, out var text, out var number)) { invalid = true; break; }
                    if (number > 0) numbers.Add(number);
                    if (!names.Add(text)) continue;
                    var scopes = TitleScopes(text);
                    int pos = -1;
                    for (int i = 0; i <= text.Length - 5; i++)
                        if (Window.At(text, i) == key && !SecondaryPosition(scopes, i))
                        {
                            if (pos >= 0) { invalid = true; break; }
                            pos = i;
                        }
                    if (invalid || pos < 0) { invalid = true; break; }
                    // Interior windows of a longer invariant name cannot propose a shorter alias.
                    if (pos > 0 && !char.IsWhiteSpace(text[pos-1]))
                    {
                        left.Observe(text[pos-1]);
                        if (!left.Stable(rows.Count)) { invalid = true; break; }
                    }
                    if (common == null) common = text[pos..];
                    else
                    {
                        int n = 5;
                        while (n < common.Length && pos+n < text.Length && common[n] == text[pos+n]) n++;
                        common = common[..n];
                    }
                }
                if (invalid || common == null || names.Count < 3 || !left.Stable(names.Count) || (numbers.Count > 0 && numbers.Count < 3)) continue;
                var literal = CompleteLiteral(common, names);
                if (literal.Length < 5 || literal.Count(char.IsLetter) < 4 || char.IsSurrogate(literal[^1])) continue;
                if (HasCompetingHeadlines(literal, names))
                {
                    competing[key] = (literal, LocalWorkIdentityKey(literal, preserveTrailingNumericDetail: true));
                    continue;
                }
                // Removing one witness must not leave a common attached extension.
                var right = new EdgeVotes();
                foreach (var text in names)
                {
                    int end = text.IndexOf(literal, StringComparison.Ordinal) + literal.Length;
                    if (end < text.Length && !char.IsWhiteSpace(text[end]) && !SecondaryPosition(TitleScopes(text), end))
                    {
                        right.Observe(text[end]);
                        if (!right.Stable(names.Count)) { invalid = true; break; }
                    }
                }
                if (invalid) continue;
                int positions = LearnPositions(literal, names);
                if (positions == 0) continue;
                var root = LocalWorkIdentityKey(literal, preserveTrailingNumericDetail: true);
                if (root.Length < 5 || ProtectedEditionKey(root) || LooksLikeBroadcastContainerLabel(root)) continue;
                var proof = ValidateBoundary(literal, names);
                if (proof.Validated && proof.Samples == names.Count)
                    learned[key] = (literal, proof with { Root = root, PositionMask = positions, LiteralTitle = literal });
            }
            dirty.Clear();
            foreach (var (window, candidate) in competing)
            {
                if (candidate.Root.Length == 0) continue;
                model.CompetingRoots.Add(candidate.Root);
                model.Attachments.Add(window, candidate.Literal);
                model.AttachmentInitials.Add(candidate.Literal[0]);
                foreach (var raw in groups[window]) model.AttachmentWitnesses.Add(raw);
            }
            model.Conflicts.UnionWith(model.CompetingRoots);
            model.Literals = new(learned);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            foreach (var (key, entry) in learned.Take(20))
                model.Witnesses[entry.Literal] = groups[key].Take(3).ToArray();
#endif
        }
    }

    private static bool LiteralSample(string raw, out string text, out int number)
    {
        text = raw;
        number = 0;
        if (raw.Length < 5 || raw.Length > 384) return false;
        if (HasRecoverySyntax(raw))
        {
            var sample = ReadEpisodeSample(raw);
            if (!sample.CanSplit) return false;
            text = sample.Stem;
            number = sample.Number;
            return true;
        }
        return !ExtractTitleSpans(raw).ProjectOnly && !EditionInTail.IsMatch(raw);
    }

    // One snapshot owns the accepted boundaries. No EPG row is allowed to train them.
    private sealed class BoundaryModel
    {
        internal readonly Dictionary<string, BoundaryProof> Titles = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, BoundaryProof> Episodes = new(StringComparer.Ordinal);
        internal readonly Dictionary<(string Stem, int Season), BoundaryProof> Whole = new();
        internal Dictionary<Window, (string Literal, BoundaryProof Proof)> Literals = new();
        private readonly Dictionary<string, BoundaryProof> literalCache = new(StringComparer.Ordinal);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        internal readonly Dictionary<string, string[]> Witnesses = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, (string Literal, string Root)> Matched = new(StringComparer.Ordinal);
        internal readonly HashSet<(string Title, string Root)> ProofUses = new();
        internal readonly HashSet<(string Title, int Year)> Decisions = new();
        internal readonly Dictionary<AIrhythmCanonicalEvidenceFacts, (string Literal, string Root, string Local, bool Chosen, bool Used)> Facts = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<AIrhythmCanonicalEvidenceFacts, string> Scores = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<AIrhythmCanonicalEvidenceFacts, string> Recovery = new(ReferenceEqualityComparer.Instance);

        internal void Audit(AIrhythmRuntimeSnapshot snapshot, AIrhythmEvidenceIdentityContext context,
            AIrhythmRecommendation[] results, AIrhythmRecommendation[] cards)
        {
            static string Q(string? s) => System.Text.Json.JsonSerializer.Serialize(s, AuditJson);
            int budget = 120, omitted = 0;
            void Detail(string message)
            {
                if (budget-- > 0) AIrhythmDataState.WriteDeveloperLog(message);
                else omitted++;
            }
            var origins = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (literal, titles) in Witnesses)
                foreach (var title in titles)
                {
                    if (!origins.TryGetValue(title, out var names)) origins[title] = names = new();
                    names.Add(literal);
                }
            if (origins.Count > 0)
                foreach (var h in snapshot.History)
                {
                    if (string.IsNullOrEmpty(h.ProgramTitle) || !origins.TryGetValue(h.ProgramTitle, out var names)
                        || !AIrhythmDataState.IsUsefulHistory(h)) continue;
                    foreach (var literal in names)
                        Detail($"LITERAL_SOURCE literal={Q(literal)} station={Q(h.ServiceName)} start={h.Start:O} raw={Q(h.ProgramTitle)}");
                    origins.Remove(h.ProgramTitle);
                    if (origins.Count == 0 || budget <= 0) break;
                }
            var selected = cards.Select(x => x.EventIdentity).ToHashSet();
            var relevant = context.ProgramFacts.Where(x => Facts.ContainsKey(x.Value)).ToArray();
            var trackedIds = relevant.Select(x => EventIdentityOf(x.Key)).ToHashSet();
            var ranked = new Dictionary<AIrhythmEventIdentity, AIrhythmRecommendation>();
            foreach (var r in results)
                if (r.EventIdentity is { } id && trackedIds.Contains(id)) ranked.TryAdd(id, r);
            int observed = 0, scored = 0, shown = 0, offered = 0, adopted = 0, changed = 0, confirmed = 0, rejected = 0;
            void Row(AIrhythmCanonicalEvidenceFacts facts, string kind, string? station, DateTimeOffset start,
                string? raw, AIrhythmEventIdentity? eventKey = null)
            {
                if (!Facts.TryGetValue(facts, out var trace)) return;
                observed++;
                var effect = !trace.Used ? "other_path" : trace.Chosen && trace.Local != facts.WorkKey ? "changed"
                    : trace.Local == facts.WorkKey ? "confirmed" : "same_result";
                if (trace.Used) adopted++;
                if (effect == "changed") changed++;
                if (effect == "confirmed") confirmed++;
                if (!trace.Used && facts.WorkKey != trace.Root) rejected++;
                string stage = Recovery.GetValueOrDefault(facts, "not_checked");
                if (stage == "offered" && trace.Used) offered++;
                var score = Scores.GetValueOrDefault(facts, "not_observed");
                if (trace.Used && Scores.ContainsKey(facts)) scored++;
                var display = eventKey != null && selected.Contains(eventKey);
                if (trace.Used && display) shown++;
                var final = eventKey is { } key && ranked.TryGetValue(key, out var rank) ? rank.Score.ToString() : "none";
                if (budget <= 0) { omitted++; return; }
                Detail($"LITERAL_RESULT literal={Q(trace.Literal)} learnedKey={Q(trace.Root)} kind={kind} station={Q(station)} start={start:O} raw={Q(raw)} local={Q(trace.Local)} work={Q(facts.WorkKey)} effect={effect} proof={trace.Used} recovery={stage} score={score} final={final} displayed={display}");
            }
            foreach (var (e, facts) in relevant) Row(facts, "guide", e.ServiceName, e.Start, e.Title, EventIdentityOf(e));
            foreach (var (h, facts) in context.HistoryFacts) Row(facts, "recording", h.ServiceName, h.Start, h.ProgramTitle);
            foreach (var (r, facts) in context.ReservationFacts) Row(facts, "reservation", r.ServiceName, r.Start, r.ProgramTitle);
            AIrhythmDataState.WriteDeveloperLog($"LITERAL_AUDIT roots={Literals.Count} matchedTexts={Matched.Count} matchedFacts={observed} adoptedFacts={adopted} changedFacts={changed} confirmedFacts={confirmed} differentWork={rejected} scoredNow={scored} displayed={shown} offeredAirings={offered} omittedRows={omitted} cache={context.ScoreReuseDetail}");
        }
        private static readonly System.Text.Json.JsonSerializerOptions AuditJson = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
#endif
        internal int LiteralMatches { get; private set; }
        internal BoundaryProof MatchLiteral(string raw)
        {
            if (Literals.Count == 0 || raw.Length > 384) return default;
            if (literalCache.TryGetValue(raw, out var saved)) return saved;
            // Most guide rows contain no learned window. Avoid parsing those rows here.
            bool candidate = false;
            for (int i = 0; i <= raw.Length - 5; i++)
                if (Literals.ContainsKey(Window.At(raw, i))) { candidate = true; break; }
            if (!candidate || !LiteralSample(raw, out var text, out int number)) return literalCache[raw] = default;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            string matchedText = "";
#endif
            var scopes = TitleScopes(text);
            BoundaryProof match = default;
            for (int i = 0; i <= text.Length - 5; i++)
            {
                if (!Literals.TryGetValue(Window.At(text,i), out var hit)
                    || !text.AsSpan(i).StartsWith(hit.Literal.AsSpan(), StringComparison.Ordinal)) continue;
                if (SecondaryPosition(scopes, i)) continue;
                if ((hit.Proof.PositionMask & LiteralPosition(text, i, hit.Literal.Length)) == 0) continue;
                if (match.Validated || Conflicts.Contains(hit.Proof.Root)) return literalCache[raw] = default;
                var end = i + hit.Literal.Length;
                if ((i > 0 && char.IsDigit(text[i-1])) || (end < text.Length && char.IsDigit(text[end])))
                    return literalCache[raw] = default;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                matchedText = hit.Literal;
#endif
                match = hit.Proof with { Episode = number, Direct = text == hit.Literal, CompleteTitle = text == hit.Literal };
            }
            if (match.Validated)
            {
                LiteralMatches++;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                Matched[raw] = (matchedText, match.Root);
#endif
            }
            return literalCache[raw] = match;
        }
        internal bool HasEpisodeEvidence => Literals.Count != 0 || Whole.Count != 0 || Episodes.Count != 0;
        internal readonly HashSet<char> AttachmentInitials = new();
        internal readonly Dictionary<Window, string> Attachments = new();
        internal readonly HashSet<string> AttachmentWitnesses = new(StringComparer.Ordinal);

        // Cross-title competition only identifies a possible attachment. Require
        // a separate raw delimiter before it and no competing structural identity.
        internal string? AttachedHeadline(string raw)
        {
            if (Attachments.Count == 0 || raw.Length > 384) return null;
            string? result = null;
            for (int i = 5; i <= raw.Length - 5; i++)
            {
                if (!AttachmentInitials.Contains(raw[i]) || !Attachments.TryGetValue(Window.At(raw, i), out var literal)
                    || !raw.AsSpan(i).StartsWith(literal.AsSpan(), StringComparison.Ordinal)
                    || SecondaryPosition(TitleScopes(raw), i)) continue;
                int end = i + literal.Length;
                if (end < raw.Length && !char.IsWhiteSpace(raw[end])
                    && !string.IsNullOrWhiteSpace(StripNonIdentityBroadcastAnnotations(raw[end..]))) continue;
                int cut = i;
                while (cut > 0 && char.IsWhiteSpace(raw[cut - 1])) cut--;
                foreach (var scope in TitleScopes(raw))
                    if (scope.Secondary && scope.Close == cut - 1 && raw[scope.Open] == '【')
                    {
                        cut = scope.Open;
                        break;
                    }
                if (cut == i || result is not null || HasRecoverySyntax(raw)
                    || IdentifyEdition(raw) is not null || BroadcastForm(raw) is "promotion" or "film"
                    || MustPreserveCompleteWorkIdentity(raw, false)
                    || EditionInTail.IsMatch(raw[end..].Normalize(NormalizationForm.FormKC))) return null;
                var parts = ParseCanonicalTitleParts(raw);
                if (parts.Episode.Length != 0 || parts.Event.Length != 0 || parts.Part.Length != 0
                    || parts.SeasonOrEdition.Length != 0 || parts.BroadcastAttribute.StartsWith("derived:", StringComparison.Ordinal))
                    return null;
                var heading = StripNonIdentityBroadcastAnnotations(raw[..cut]).Trim();
                if (heading.Count(char.IsLetterOrDigit) < 5 || heading.Contains('×')) return null;
                var key = EvidenceSeriesKey(heading);
                if (key.Length < 5 || ProtectedEditionKey(key) || LooksLikeBroadcastContainerLabel(key)
                    || CompetingRoots.Contains(key) || !EvidenceSeriesKey(raw).StartsWith(key, StringComparison.Ordinal))
                    return null;
                result = key;
            }
            return result;
        }

        internal readonly HashSet<string> CompetingRoots = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Conflicts = new(StringComparer.Ordinal);

        internal void Learn(SpanIndex index, Dictionary<string, BoundaryProof> destination,
            Dictionary<string, Dictionary<int, int>>? numbers = null)
        {
            foreach (var (root, names) in index.Postings)
            {
                if (names.Count < 3 || root.Length < 5 || ProtectedEditionKey(root)
                    || LooksLikeBroadcastContainerLabel(root)) continue;
                if (numbers != null && (!numbers.TryGetValue(root, out var distinct) || distinct.Count < 3)) continue;
                var proof = index.Assess(root, names);
                if (proof.Samples >= 3) destination[root] = proof;
            }
        }

        // A guide spelling can be matched only against episodes actually recorded.
        // Never add guide rows to the durable corpus or reuse a derived match as a witness.
        internal readonly Dictionary<(string Stem, int Season), HashSet<int>> RecordedNumbers = new();
        private readonly Dictionary<string, List<EpisodeSample>> paired = new(StringComparer.Ordinal);
        private readonly Dictionary<EpisodeSample, BoundaryProof> verified = new();
        internal int PairedCount => verified.Count;
        internal int PairedRoots { get; private set; }

        private sealed class Node
        {
            internal readonly Dictionary<char, Node> Children = new();
            internal string? Key;
        }
        private Node? index;
        private int input, excluded, direct, searched, missing, multiple, differentNumber, numeric, accepted;
        private int insufficient, unstable, conflicting;
        internal string PairReport => $"pairInput={input} excluded={excluded} directStem={direct} searched={searched} noStem={missing} ambiguous={multiple} episodeMismatch={differentNumber} numericContext={numeric} eligibleRows={accepted} insufficientGroups={insufficient} unstableGroups={unstable} conflictGroups={conflicting}";

        private Node BuildIndex()
        {
            var root = new Node();
            foreach (var key in RecordedNumbers.Keys)
            {
                var node = root;
                foreach (var c in key.Stem)
                {
                    if (!node.Children.TryGetValue(c, out var child))
                        node.Children[c] = child = new Node();
                    node = child;
                }
                node.Key = key.Stem;
            }
            return root;
        }

        internal void CompareSpelling(string? raw, string? genre)
        {
            input++;
            if (RecordedNumbers.Count == 0 || string.IsNullOrWhiteSpace(raw) || raw.Length > 384
                || IsFilmGenre(genre)) { excluded++; return; }
            var sample = ReadEpisodeSample(raw);
            if (sample.Number == 0) { excluded++; return; }
            if (Whole.ContainsKey((sample.Stem, sample.Season))) { direct++; return; }
            if (!sample.CanSplit) { excluded++; return; }
            searched++;
            var text = sample.Stem;
            var root = index ??= BuildIndex();
            var scopes = TitleScopes(text);
            string? anchor = null;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                var node = root;
                for (int j = i; j < text.Length; j++)
                {
                    if (!node.Children.TryGetValue(text[j], out var child)) break;
                    node = child;
                    if (node.Key == null || SecondaryPosition(scopes, i)) continue;
                    if (anchor != null) { multiple++; return; }
                    anchor = node.Key;
                    start = i;
                }
            }
            if (anchor == null) { missing++; return; }
            if (!RecordedNumbers[(anchor, sample.Season)].Contains(sample.Number))
            { differentNumber++; return; }
            for (int i = 0; i < text.Length; i++)
                if ((i < start || i >= start + anchor.Length) && char.IsDigit(text[i]))
                { numeric++; return; }
            accepted++;
            if (!paired.TryGetValue(anchor, out var rows)) paired[anchor] = rows = new();
            rows.Add(sample);
        }

        internal void SealPairs()
        {
            foreach (var (anchor, rows) in paired)
            {
                if (!rows.Select(x => x.Number).Distinct().Skip(1).Any()) { insufficient++; continue; }
                // A recurring attached extension may be part of a longer work or sequel.
                // Do not infer a shorter title from changing text beyond that extension.
                var edges = new Dictionary<(bool Left, char Value), HashSet<int>>();
                bool SharedEdge(bool left, char c, int number)
                {
                    if (char.IsWhiteSpace(c)) return false;
                    if (!edges.TryGetValue((left, c), out var seen)) edges[(left, c)] = seen = new();
                    seen.Add(number);
                    return seen.Count > 1;
                }
                bool extended = false;
                foreach (var row in rows)
                {
                    int at = row.Stem.IndexOf(anchor, StringComparison.Ordinal);
                    int end = at + anchor.Length;
                    if ((at > 0 && SharedEdge(true, row.Stem[at - 1], row.Number))
                        || (end < row.Stem.Length && !SecondaryPosition(TitleScopes(row.Stem), end) && SharedEdge(false, row.Stem[end], row.Number)))
                    { extended = true; break; }
                }
                if (extended) { unstable++; continue; }
                var names = rows.Select(x => x.Stem).Append(anchor).Distinct(StringComparer.Ordinal).ToArray();
                var proof = ValidateBoundary(anchor, names);
                if (!proof.Validated) { unstable++; continue; }
                var root = Whole[(anchor, 0)].Root;
                if (Conflicts.Contains(root)) { conflicting++; continue; }
                PairedRoots++;
                foreach (var row in rows)
                    verified[row] = proof with { Root = root, LiteralTitle = anchor, Episode = row.Number, Season = row.Season };
            }
            index = null;
            paired.Clear();
            RecordedNumbers.Clear();
        }

        private readonly Dictionary<string, BoundaryProof> resolved = new(StringComparer.Ordinal);
        internal BoundaryProof ResolveEpisode(string title)
        {
            if (resolved.TryGetValue(title, out var prior)) return prior;
            var sample = ReadEpisodeSample(title);
            if (sample.Number == 0) return default;
            if (!Whole.TryGetValue((sample.Stem, sample.Season), out var proof))
            {
                if (!sample.CanSplit) return default;
                proof = ResolveStem(sample);
                if (verified.TryGetValue(sample, out var pair))
                {
                    if (proof.Validated && proof.Root != pair.Root) return default;
                    proof = pair;
                }
            }
            if (proof.Validated && !proof.Direct && (CompetingRoots.Contains(proof.Root) || SecondaryWork(sample.Stem, proof.Root))) return default;
            return resolved[title] = proof with { Episode = sample.Number, Season = sample.Season };
        }

        private BoundaryProof ResolveStem(EpisodeSample sample)
        {
            var spans = ExtractTitleSpans(sample.Stem);
            if (Conflicts.Contains(spans.Work)) return default;
            if (Episodes.TryGetValue(spans.Work, out var whole) && whole.Validated) return whole;
            BoundaryProof best = default;
            foreach (var part in spans.Parts)
            {
                if (!Episodes.TryGetValue(part, out var proof) || !proof.Validated) continue;
                if (best.Samples == 0 || part.Length > best.Root.Length) best = proof;
            }
            if (best.Samples > 0)
                foreach (var part in spans.Parts)
                    if (Episodes.TryGetValue(part, out var other) && other.Validated
                        && !best.Root.Contains(part, StringComparison.Ordinal)) return default;
            return best;
        }

        internal string Fingerprint()
        {
            static string Encode(Dictionary<string, BoundaryProof> map) => string.Join(";",
                map.OrderBy(x => x.Key, StringComparer.Ordinal)
                    .Select(x => $"{x.Key.Length}:{x.Key}:{x.Value.Confirmed}/{x.Value.Samples}"));
            var whole = string.Join(";", Whole.OrderBy(x => x.Key.Stem, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Season)
                .Select(x => $"{x.Key.Stem.Length}:{x.Key.Stem}:{x.Key.Season}:{x.Value.Root}:{x.Value.Samples}"));
            var pairs = string.Join(";", verified.OrderBy(x => x.Key.Stem, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Number)
                .Select(x => $"{x.Key.Stem.Length}:{x.Key.Stem}:{x.Key.Number}:{x.Value.Root}:{x.Value.Samples}"));
            var literals = string.Join(";", Literals.Values.OrderBy(x => x.Literal, StringComparer.Ordinal)
                .Select(x => $"{x.Literal.Length}:{x.Literal}:{x.Proof.Root}:{x.Proof.Samples}:{x.Proof.PositionMask}"));
            return "492|" + string.Join(";", Attachments.Values.Order(StringComparer.Ordinal)) + "|" + literals + "|" + pairs + "|" + whole + "|" + Encode(Titles) + "|" + Encode(Episodes) + "|" + string.Join(";", Conflicts.Order(StringComparer.Ordinal));
        }
    }

    private static BoundaryProof SharedProof(string title, string local, string work, AIrhythmEvidenceIdentityContext context)
    {
        if (context.WorkAliases is not WorkAliasTable table) return default;
        var model = table.Boundaries;
        if (model.HasEpisodeEvidence && HasRecoverySyntax(title))
        {
            var episode = model.ResolveEpisode(title);
            if (episode.Validated) return episode.Root == work ? episode with { Direct = local == work } : default;
        }
        var literal = model.MatchLiteral(title);
        if (literal.Validated && literal.Root == work)
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            model.ProofUses.Add((title, work));
#endif
            return literal;
        }
        return local == work ? default : model.Titles.GetValueOrDefault(work);
    }
}
