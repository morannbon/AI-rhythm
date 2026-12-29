namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmRecommendationEngine
{
    internal sealed record RecoveryIssue(TvAirRecordingHistoryDto Source, DateTimeOffset BroadcastStart,
        bool Failure, long Severity);
    internal sealed record RecoveryOffer(AIrhythmRecoveryBroadcastIdentity Identity, RecoveryIssue Issue,
        TvAirProgramEventDto Event);
    internal sealed record RecoveryProjection(TvAirRecordingHistoryDto[] Pending, RecoveryOffer[] Offers,
        int Unresolved, int Resolved, int Deferred)
    {
        internal IReadOnlyDictionary<AIrhythmRecoveryBroadcastIdentity, RecoveryIssue> Issues { get; init; }
            = new Dictionary<AIrhythmRecoveryBroadcastIdentity, RecoveryIssue>();
        internal IReadOnlyList<(AIrhythmRecoveryBroadcastIdentity Key, TvAirProgramEventDto Event)> Unmatched { get; init; }
            = Array.Empty<(AIrhythmRecoveryBroadcastIdentity, TvAirProgramEventDto)>();
        internal IReadOnlyList<TvAirProgramEventDto> FilmGuide { get; init; } = Array.Empty<TvAirProgramEventDto>();
        internal static readonly RecoveryProjection Empty = new(Array.Empty<TvAirRecordingHistoryDto>(),
            Array.Empty<RecoveryOffer>(), 0, 0, 0);
    }

    internal static RecoveryProjection BuildRecoveryPlan(IReadOnlyList<TvAirRecordingHistoryDto> recordings,
        IReadOnlyList<TvAirRecordingHistoryDto> clean, IReadOnlyList<TvAirProgramEventDto> programmes, DateTimeOffset now)
    {
        var recoveryResolution = new RecoveryResolutionIndex(clean);
        var unresolvedIssues = new Dictionary<AIrhythmRecoveryBroadcastIdentity, RecoveryIssue>();
        var pending = new List<TvAirRecordingHistoryDto>();
        var candidates = new List<(TvAirRecordingHistoryDto Row, AIrhythmRecoveryBroadcastIdentity Key)>();
        var pendingByTitle = new Dictionary<(string Title, int Season), List<AIrhythmRecoveryBroadcastIdentity>>();
        var resolved = 0;
        var deferred = 0;
        foreach (var source in recordings)
        {
            if (!AIrhythmRecoveryEvidencePolicy.IsDefective(source)) continue;
            if (!recoveryResolution.TryIdentity(source, out var identity))
            {
                deferred++;
                pending.Add(source);
                continue;
            }
            if (recoveryResolution.IsResolved(identity) && recoveryResolution.ContentAgrees(source, identity))
            {
                resolved++;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                AIrhythmDataState.WriteDeveloperLog($"RECOVERY_CONTENT_RESOLVED station={source.ServiceName} programme={source.ProgramTitle} scheduled={source.ScheduledStartTime:yyyy-MM-dd HH:mm} reason=verified_clean");
#endif
                continue;
            }
            pending.Add(source);
            candidates.Add((source, identity));
        }
        // Separate conflicting editions before choosing one representative per content.
        // The EPG is consulted only after clean-recording resolution has finished.
        if (candidates.Any(x => x.Key.Form == "standalone"))
            recoveryResolution.LearnAirings(pending, programmes);
        foreach (var (source, keyBeforeOffers) in candidates)
        {
            var identity = recoveryResolution.OfferSource(source, keyBeforeOffers);
            if (identity.Form == "standalone" && !unresolvedIssues.ContainsKey(identity))
            {
                var key = (identity.CompleteTitle, identity.SeasonNumber);
                if (!pendingByTitle.TryGetValue(key, out var bucket)) pendingByTitle[key] = bucket = new();
                var equivalent = bucket.Where(x => RecoveryResolutionIndex.Equivalent(x, identity)).Take(2).ToArray();
                if (equivalent.Length == 1) identity = equivalent[0];
                else bucket.Add(identity);
            }
            var started = source.ScheduledStartTime == default ? source.Start : source.ScheduledStartTime;
            var failed = AIrhythmRecoveryEvidencePolicy.IsFailure(source);
            var severity = failed ? long.MaxValue / 4 : AIrhythmRecoveryEvidencePolicy.QualitySeverity(source);
            if (!unresolvedIssues.TryGetValue(identity, out var previous) || started > previous.BroadcastStart
                || (started == previous.BroadcastStart && severity > previous.Severity))
                unresolvedIssues[identity] = new RecoveryIssue(source, started, failed, severity);
        }
        var offers = new List<RecoveryOffer>();
        var unmatched = new List<(AIrhythmRecoveryBroadcastIdentity, TvAirProgramEventDto)>();
        if (unresolvedIssues.Count > 0)
        {
            // Reject only impossible identities. The canonical parser still checks
            // series, season, length, descriptions and the current time.
            var numbers = unresolvedIssues.Keys.Where(x => x.Form is "series" or "exact_episode")
                .Select(x => x.EpisodeNumber).ToHashSet();
            // Only a declared single episode or a verified member of an explicit
            // range can use a title span. Keep this offer index separate from the
            // authoritative clean-recording history.
            var episodeTitles = new Dictionary<(int Season, int Number, string Text),
                HashSet<AIrhythmRecoveryBroadcastIdentity>>();
            foreach (var (sourceKey, issue) in unresolvedIssues)
            {
                if (sourceKey.Form != "series") continue;
                foreach (var part in EpisodeTitleParts(issue.Source.ProgramTitle, sourceKey))
                {
                    var key = (sourceKey.SeasonNumber, sourceKey.EpisodeNumber, part);
                    if (!episodeTitles.TryGetValue(key, out var matches)) episodeTitles[key] = matches = new();
                    matches.Add(sourceKey);
                }
            }

            void MatchOffer(AIrhythmRecoveryBroadcastIdentity target, TvAirProgramEventDto airing)
            {
                if (unresolvedIssues.ContainsKey(target) || target.Form != "series")
                {
                    AddOffer(target, airing);
                    return;
                }
                AIrhythmRecoveryBroadcastIdentity? unique = null;
                foreach (var part in EpisodeTitleParts(airing.Title, target))
                {
                    if (!episodeTitles.TryGetValue((target.SeasonNumber, target.EpisodeNumber, part), out var matches))
                        continue;
                    foreach (var sourceKey in matches)
                    {
                        // A shared fragment of two unrelated titles cannot justify a match.
                        if (part != target.Work && part != sourceKey.Work) continue;
                        if (unique.HasValue && unique.Value != sourceKey) return;
                        unique = sourceKey;
                    }
                }
                if (unique.HasValue) AddOffer(unique.Value, airing);
                else if (numbers.Contains(target.EpisodeNumber) && !AIrhythmDataState.ReadRecoveryRange(airing.Title).HasValue)
                    unmatched.Add((target, airing));
            }
            var films = unresolvedIssues.Keys.Where(x => x.Form == "film")
                .Select(x => x.CompleteTitle).ToHashSet(StringComparer.Ordinal);
            var standalone = unresolvedIssues.Keys.Where(x => x.Form == "standalone")
                .ToLookup(x => (x.CompleteTitle, x.SeasonNumber));
            var standaloneTitles = standalone.Select(x => x.Key.CompleteTitle).ToHashSet(StringComparer.Ordinal);


            bool CanContribute(string title)
            {
                if (string.IsNullOrWhiteSpace(title)) return false;
                if (!HasRecoverySyntax(title))
                    return (standaloneTitles.Count > 0 && standaloneTitles.Contains(StandaloneTitleKey(title)))
                        || (films.Count > 0 && films.Contains(RecoveryFilmTitle(title)));
                if (numbers.Count == 0) return false;
                if (AIrhythmDataState.TryRecoveryEpisodeKey(title, out var key)
                    && int.TryParse(key.AsSpan(key.LastIndexOf('#') + 1), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var number) && numbers.Contains(number)) return true;
                if (AIrhythmDataState.TryRecoveryMultiEpisodeRange(title, out _, out var first, out var last))
                    for (var part = first; part <= last; part++) if (numbers.Contains(part)) return true;
                return false;
            }
            foreach (var eventRow in programmes)
            {
                if (eventRow.Start <= now || !CanContribute(eventRow.Title)) continue;
                if (recoveryResolution.TryEventIdentity(eventRow, out var identity))
                {
                    if (!unresolvedIssues.ContainsKey(identity) && identity.Form == "standalone")
                    {
                        var possible = standalone[(identity.CompleteTitle, identity.SeasonNumber)].Where(x => recoveryResolution.CanMatchOffer(x, identity)).Take(2).ToArray();
                        if (possible.Length != 1) continue;
                        identity = possible[0];
                    }
                    MatchOffer(identity, eventRow);
                }
                else if (AIrhythmDataState.TryRecoveryMultiEpisodeRange(eventRow.Title, out _, out _, out _))
                {
                    foreach (var part in recoveryResolution.RangeIdentities(eventRow.Title, ServiceIdentityOf(eventRow), eventRow.Genre, numbers))
                        MatchOffer(part, eventRow);
                }
            }
        }
        return new RecoveryProjection(pending.ToArray(), offers.ToArray(), unresolvedIssues.Count, resolved, deferred)
        {
            Issues = unresolvedIssues, Unmatched = unmatched,
            FilmGuide = unresolvedIssues.Keys.Any(key => key.Form == "film") ? programmes : Array.Empty<TvAirProgramEventDto>()
        };

        void AddOffer(AIrhythmRecoveryBroadcastIdentity identity, TvAirProgramEventDto eventRow)
        {
            if (unresolvedIssues.TryGetValue(identity, out var issue)
                && AIrhythmRecoveryEvidencePolicy.IsLaterFutureBroadcast(issue.BroadcastStart, eventRow.Start, now))
                offers.Add(new RecoveryOffer(identity, issue, eventRow));
        }
    }

    // Join offers only. No learned spelling can certify a clean recording.
    private static void AddQuotedFilmOffers(RecoveryProjection plan, AIrhythmEvidenceIdentityContext context,
        DateTimeOffset now, List<RecoveryOffer> offers)
    {
        if (plan.FilmGuide.Count == 0 || !context.QuoteRoles.HasFrames) return;
        static bool HasEditionTag(string title) => title.IndexOfAny(['[', '［']) >= 0
            && RecoveryEditionText(title) != AIrhythmDataState.RecoveryText(title);
        var sources = new Dictionary<string, AIrhythmRecoveryBroadcastIdentity?>(StringComparer.Ordinal);
        var projected = new HashSet<AIrhythmRecoveryBroadcastIdentity>();
        foreach (var (key, issue) in plan.Issues)
        {
            if (key.Form != "film") continue;
            var title = issue.Source.ProgramTitle;
            if (HasEditionTag(title)) continue;
            var head = context.QuoteRoles.Head(title);
            if (head is not null) projected.Add(key);
            var label = head ?? StripNonIdentityBroadcastAnnotations(title).Trim();
            if (label.Length > 0 && !sources.TryAdd(label, key)) sources[label] = null;
        }
        if (sources.Count == 0) return;
        var used = offers.Select(x => EventIdentityOf(x.Event)).ToHashSet();
        foreach (var airing in plan.FilmGuide)
        {
            if (airing.Start <= now || string.IsNullOrWhiteSpace(airing.Title)
                || !IsFilmGenre(airing.Genre) || HasEditionTag(airing.Title)) continue;
            var head = context.QuoteRoles.Head(airing.Title);
            if (head is null && projected.Count == 0) continue;
            var label = head ?? StripNonIdentityBroadcastAnnotations(airing.Title).Trim();
            if (!sources.TryGetValue(label, out var candidate) || candidate is not { } id
                || (head is null && !projected.Contains(id))) continue;
            var issue = plan.Issues[id];
            if (!AIrhythmRecoveryEvidencePolicy.IsLaterFutureBroadcast(issue.BroadcastStart, airing.Start, now)
                || !TryCanonicalRecoveryBroadcastIdentity(airing.Title, airing.Genre, ServiceIdentityOf(airing),
                    context, out var target, airing.DurationSeconds) || target.Form != "film"
                || !used.Add(EventIdentityOf(airing))) continue;
            offers.Add(new RecoveryOffer(id, issue, airing));
        }
    }

    // The strict plan is immutable and is the only authority on clean recordings.
    // Bind only the already filtered, unmatched airings after the current learner pass.
    internal static RecoveryProjection ApplySharedIdentity(RecoveryProjection plan,
        AIrhythmEvidenceIdentityContext context, DateTimeOffset now)
    {
        var unresolvedIssues = plan.Issues;
        var offers = plan.Offers.Where(x => x.Event.Start > now).ToList();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var exactCount = offers.Count;
        var coveredAtEntry = offers.Select(x => x.Identity).ToHashSet();
        int protectedSources = 0, insufficientSources = 0, otherRejected = 0, alreadyCovered = 0;
        int seriesSources = 0, supportedSources = 0, eligibleAirings = 0, workHits = 0;
        int ambiguousHits = 0, rejectedEvidence = 0, rawConflicts = 0, completePairs = 0, timingRejected = 0;
#endif
        AddQuotedFilmOffers(plan, context, now, offers);
        if (plan.Unmatched.Count > 0 && context.WorkAliases is WorkAliasTable table
            && table.Boundaries.HasEpisodeEvidence)
        {
            var sources = new Dictionary<(string Work, int Season, int Number),
                AIrhythmRecoveryBroadcastIdentity?>();
            var episodes = new HashSet<(int Season, int Number)>();
            foreach (var (id, issue) in unresolvedIssues)
            {
                if (id.Form != "series") continue;
                var facts = CanonicalEvidenceFacts(issue.Source, context);
                var decision = SharedEpisodeStatus(id, facts);
                var agrees = decision == EpisodeDecision.Verified;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                seriesSources++;
                if (agrees) supportedSources++;
                else
                {
                    if (decision is EpisodeDecision.ProtectedEdition or EpisodeDecision.Film) protectedSources++;
                    else if (decision == EpisodeDecision.NoBoundary) insufficientSources++;
                    else otherRejected++;
                    bool hasOffer = coveredAtEntry.Contains(id);
                    if (hasOffer) alreadyCovered++;
                    if (seriesSources - supportedSources <= 40)
                    {
                        var row = issue.Source;
                        AIrhythmDataState.WriteDeveloperLog($"SHARED_SOURCE_REVIEW station={row.ServiceName} start={issue.BroadcastStart:O} raw={row.ProgramTitle} genre={row.Genre} reason={decision} existingOffer={hasOffer} sourceWork={id.Work} classifiedWork={facts.WorkKey} season={id.SeasonNumber} episode={id.EpisodeNumber} evidenceSeason={facts.Proof.Season} evidenceEpisode={facts.Proof.Episode} samples={facts.Proof.Samples} confirmed={facts.Proof.Confirmed}");
                    }
                }
                if (table.Boundaries.Facts.ContainsKey(facts))
                    table.Boundaries.Recovery[facts] = agrees ? "source" : decision.ToString();
#endif
                if (!agrees) continue;
                episodes.Add((id.SeasonNumber, id.EpisodeNumber));
                var key = (facts.WorkKey, id.SeasonNumber, id.EpisodeNumber);
                if (!sources.TryAdd(key, id)) sources[key] = null;
            }
            foreach (var (id, airing) in plan.Unmatched)
            {
                if (sources.Count == 0) break;
                if (airing.Start <= now || !episodes.Contains((id.SeasonNumber, id.EpisodeNumber))) continue;
                var facts = CanonicalEvidenceFacts(airing, context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                eligibleAirings++;
                void Trace(string stage)
                {
                    if (table.Boundaries.Facts.ContainsKey(facts)) table.Boundaries.Recovery[facts] = stage;
                }
#endif
                if (!sources.TryGetValue((facts.WorkKey, id.SeasonNumber, id.EpisodeNumber), out var source))
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    Trace("different_work");
#endif
                    continue;
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                workHits++;
#endif
                if (!source.HasValue)
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    ambiguousHits++;
                    Trace("ambiguous");
#endif
                    continue;
                }
                var airingDecision = SharedEpisodeStatus(id, facts);
                if (airingDecision != EpisodeDecision.Verified)
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    rejectedEvidence++;
                    Trace(airingDecision.ToString());
#endif
                    continue;
                }
                var issue = unresolvedIssues[source.Value];
                var sourceProof = CanonicalEvidenceFacts(issue.Source, context).Proof;
                if (sourceProof.LiteralTitle is { } original && facts.Proof.LiteralTitle is { } observed
                    && !string.Equals(original, observed, StringComparison.Ordinal))
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    rawConflicts++;
                    Trace("literal_conflict");
#endif
                    continue;
                }
                if (facts.Proof.RequiresExactMatch && sourceProof.RequiresExactMatch)
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    completePairs++;
                    Trace("both_direct");
#endif
                    continue;
                }
                if (!AIrhythmRecoveryEvidencePolicy.IsLaterFutureBroadcast(issue.BroadcastStart, airing.Start, now))
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    timingRejected++;
                    Trace("not_later");
#endif
                    continue;
                }
                offers.Add(new RecoveryOffer(source.Value, issue, airing));
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                Trace("offered");
#endif
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        AIrhythmDataState.WriteDeveloperLog($"SHARED_RECOVERY_JOIN existingOffers={exactCount} unresolved={unresolvedIssues.Count} evaluatedSeries={seriesSources} verifiedSources={supportedSources} protectedSources={protectedSources} missingBoundary={insufficientSources} conflictingSources={otherRejected} rejectedWithOffer={alreadyCovered} unmatched={plan.Unmatched.Count} eligibleAirings={eligibleAirings} workHits={workHits} ambiguous={ambiguousHits} episodeRejected={rejectedEvidence} literalConflict={rawConflicts} bothDirect={completePairs} notLater={timingRejected} added={offers.Count-exactCount}");
        var model = (context.WorkAliases as WorkAliasTable)?.Boundaries;
        AIrhythmDataState.WriteDeveloperLog($"SHARED_BOUNDARY_VALIDATION literalRoots={model?.Literals.Count ?? 0} literalMatches={model?.LiteralMatches ?? 0} titleRoots={model?.Titles.Count ?? 0} wholeEpisodeRoots={model?.Whole.Count ?? 0} {model?.PairReport} pairedRoots={model?.PairedRoots ?? 0} pairedSpellings={model?.PairedCount ?? 0} variantEpisodeRoots={model?.Episodes.Count ?? 0} validatedVariants={model?.Episodes.Values.Count(x => x.Validated) ?? 0} wholeObservations={model?.Whole.Values.Sum(x => x.Samples) ?? 0} directEventUses={context.ProgramFacts.Values.Count(x => x.Proof is { Direct: true, Validated: true })} directRecordingUses={context.HistoryFacts.Values.Count(x => x.Proof is { Direct: true, Validated: true })} conflicts={model?.Conflicts.Count ?? 0} unmatchedAirings={plan.Unmatched.Count} learnedOffers={offers.Count - exactCount} cleanMutation=False");
        var covered = offers.Select(x => x.Identity).ToHashSet();
        var missing = unresolvedIssues.Where(pair => !covered.Contains(pair.Key)).ToArray();
        AIrhythmDataState.WriteDeveloperLog($"RECOVERY_CONTENT_COVERAGE attempts={plan.Pending.Length + plan.Resolved} pendingAttempts={plan.Pending.Length} unresolvedContents={unresolvedIssues.Count} offeredContents={covered.Count} withoutOffer={missing.Length} deferredAttempts={plan.Deferred} distinctBroadcasts={offers.Select(x => EventIdentityOf(x.Event)).Distinct().Count()}");
        foreach (var pair in missing.Take(40))
        {
            var issue = pair.Value;
            AIrhythmDataState.WriteDeveloperLog($"RECOVERY_WITHOUT_OFFER station={issue.Source.ServiceName} programme={issue.Source.ProgramTitle} scheduled={issue.BroadcastStart:O} genre={issue.Source.Genre} form={pair.Key.Form} season={pair.Key.SeasonNumber} episode={pair.Key.EpisodeNumber} result=no_verified_future_match");
        }
#endif
        return plan with { Offers = offers.ToArray(), FilmGuide = Array.Empty<TvAirProgramEventDto>(), Unmatched = Array.Empty<(AIrhythmRecoveryBroadcastIdentity, TvAirProgramEventDto)>() };
    }

    private enum EpisodeDecision
    {
        Verified, NotSeries, ProtectedEdition, Film, NoBoundary, SeasonMismatch, EpisodeMismatch, WorkMismatch
    }

    // Classification is identical for defective recordings and future airings.
    // A missing proof has default season/episode values, never a positive mismatch.
    private static EpisodeDecision SharedEpisodeStatus(AIrhythmRecoveryBroadcastIdentity id, AIrhythmCanonicalEvidenceFacts facts)
    {
        if (id.Form != "series") return EpisodeDecision.NotSeries;
        if (ProtectedEditionKey(id.Work) || ProtectedEditionKey(facts.WorkKey)) return EpisodeDecision.ProtectedEdition;
        if (IsFilmGenre(facts.GenreKey)) return EpisodeDecision.Film;
        var proof = facts.Proof;
        if (!proof.Validated || proof.Episode <= 0) return EpisodeDecision.NoBoundary;
        if (proof.Season != id.SeasonNumber) return EpisodeDecision.SeasonMismatch;
        if (proof.Episode != id.EpisodeNumber) return EpisodeDecision.EpisodeMismatch;
        return proof.Root == facts.WorkKey ? EpisodeDecision.Verified : EpisodeDecision.WorkMismatch;
    }

    private static IEnumerable<string> EpisodeTitleParts(string? raw, AIrhythmRecoveryBroadcastIdentity identity)
    {
        yield return identity.Work;
        if (string.IsNullOrWhiteSpace(raw) || ProtectedEditionKey(identity.Work)) yield break;
        string stem;
        if (AIrhythmDataState.ReadRecoveryRange(raw) is { } range)
            stem = range.TitleStem;
        else
        {
            var text = StripNonIdentityBroadcastAnnotations(AIrhythmDataState.RecoveryText(raw));
            var marker = Regex.Match(text, AIrhythmDataState.RecoveryEpisodeMarkerPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!marker.Success) yield break;
            stem = text[..marker.Index].Trim();
        }
        if (stem.Length == 0 || EditionInTail.IsMatch(stem)) yield break;
        var sample = ExtractTitleSpans(stem);
        if (sample.ProjectOnly || sample.Work != identity.Work) yield break;
        foreach (var part in sample.Parts) yield return part;
    }

    private const int RecoveryPageSize = 6;

    internal static (int Page, int PageCount, int Offset, int Count) RecoveryPageBounds(int total, string? requested)
    {
        if (total <= 0) return (1, 1, 0, 0);
        var pageCount = 1 + (total - 1) / RecoveryPageSize;
        var page = int.TryParse(requested, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, pageCount) : 1;
        var offset = (page - 1) * RecoveryPageSize;
        return (page, pageCount, offset, Math.Min(RecoveryPageSize, total - offset));
    }

    // Each containment must include the shorter key's prefix somewhere in the
    // longer one. Only WorkMatches can accept a non-exact pair.
    private sealed class DiscoveryWorkIndex
    {
        private readonly HashSet<string> exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> prefixes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> windows = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> supplementary = new();

        private static void Add(Dictionary<string, List<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var bucket)) map.Add(key, bucket = new List<string>());
            if (bucket.Count == 0 || !ReferenceEquals(bucket[^1], value)) bucket.Add(value);
        }

        internal DiscoveryWorkIndex(IEnumerable<string> works)
        {
            foreach (var work in works)
            {
                if (!exact.Add(work) || work.Length < MinimumRelatedWorkLength) continue;
                // Never split a surrogate pair when comparing case-insensitive keys.
                if (work.Any(char.IsSurrogate)) { supplementary.Add(work); continue; }
                Add(prefixes, work[..3], work);
                for (var i = 0; i <= work.Length - MinimumRelatedWorkLength; i++)
                    Add(windows, work.Substring(i, 3), work);
            }
        }

        internal bool ContainsExact(string work) => exact.Contains(work);

        internal bool Matches(string work)
        {
            if (ContainsExact(work)) return true;
            if (work.Length < MinimumRelatedWorkLength) return false;
            if (work.Any(char.IsSurrogate)) return exact.Any(other => WorkMatches(other, work));
            foreach (var other in supplementary)
                if (WorkMatches(other, work)) return true;
            if (windows.TryGetValue(work[..3], out var longer))
                foreach (var other in longer)
                    if (other.Length > work.Length && WorkMatches(other, work)) return true;
            for (var i = 0; i <= work.Length - MinimumRelatedWorkLength; i++)
                if (prefixes.TryGetValue(work.Substring(i, 3), out var shorter))
                    foreach (var other in shorter)
                        if (other.Length < work.Length && WorkMatches(other, work)) return true;
            return false;
        }
    }

    private static string BuildDiscovery(
        RuntimeUiRenderContext context,
        AIrhythmRuntimeSnapshot snapshot,
        IReadOnlyList<AIrhythmRecommendation> allRecommendations,
        IReadOnlyList<AIrhythmRecommendation> recommendations,
        AIrhythmEvidenceIdentityContext identityContext,
        IReadOnlyList<AIrhythmInterestSignal> interestSignals)
    {
        var now = DateTimeOffset.Now;
        var preferenceReservations = snapshot.Reservations
            .Where(x => !AIrhythmPreferenceOriginPolicy.IsExcludedReservation(x)).ToArray();
        var preferenceRecordings = PreferenceRecordingHistory(snapshot).ToArray();
        var reservedWorks = preferenceReservations
            .Select(x => CanonicalWorkKey(x, identityContext))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var recordedWorks = preferenceRecordings
            .Select(x => CanonicalWorkKey(x, identityContext))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var automatedWorks = snapshot.Reservations
            .Where(x => x.Intent is TvAirReservationIntent.AutomaticSearch or TvAirReservationIntent.KeywordRule)
            .Select(x => CanonicalWorkKey(x, identityContext))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var interestWorks = interestSignals
            .Select(x => x.SeriesKey)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var reserved = reservedWorks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recorded = recordedWorks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        TvAirProgramEventDto? EventOf(AIrhythmRecommendation item)
            => identityContext.FindRenderEvent(snapshot, item.EventIdentity);

        bool ContainsAny(string text, params string[] markers)
            => markers.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));

        var knownIndex = new DiscoveryWorkIndex(recordedWorks.Concat(reservedWorks).Concat(automatedWorks));
        var interestIndex = new DiscoveryWorkIndex(interestWorks);

        // 保存・読込 — A render owns one immutable recommendation population. All shelf objectives and diagnostics
        // use this one evidence projection; no cross-render or persisted cache.
        var ruleTrackingByCandidate = new Dictionary<AIrhythmRecommendation, bool>(ReferenceEqualityComparer.Instance);
        var knownnessByCandidate = new Dictionary<AIrhythmRecommendation, double>(ReferenceEqualityComparer.Instance);
        var axesByCandidate = new Dictionary<AIrhythmRecommendation, (double Knownness, double Novelty, double Plausibility)>(ReferenceEqualityComparer.Instance);
        var fuzzyKnownnessByWork = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        bool IsTrackedByKeywordRule(AIrhythmRecommendation item)
        {
            if (ruleTrackingByCandidate.TryGetValue(item, out var tracked)) return tracked;
            tracked = EvaluateTrackedByKeywordRule(item);
            ruleTrackingByCandidate.Add(item, tracked);
            return tracked;
        }

        bool EvaluateTrackedByKeywordRule(AIrhythmRecommendation item)
        {
            var e = EventOf(item);
            if (e is null || snapshot.KeywordRules.Count == 0)
                return false;
            foreach (var rule in snapshot.KeywordRules)
            {
                if (!rule.Enabled || !RuleServiceAllowed(rule, e))
                    continue;
                var selected = new List<string>(4);
                if (rule.SearchTitle) selected.Add(e.Title);
                if (rule.SearchOutline && !string.IsNullOrWhiteSpace(e.Summary)) selected.Add(e.Summary!);
                if (rule.SearchDetail && !string.IsNullOrWhiteSpace(e.Detail)) selected.Add(e.Detail!);
                if (rule.SearchCast && !string.IsNullOrWhiteSpace(e.ExtendedItems)) selected.Add(e.ExtendedItems!);
                // 文字列解析 — Rules without explicit search fields match the title.
                if (selected.Count == 0) selected.Add(e.Title);
                var text = string.Join(" ", selected);
                if (!RuleTextMatch(text, rule.Pattern, rule.UseRegex))
                    continue;
                if (!string.IsNullOrWhiteSpace(rule.ExcludePattern)
                    && RuleTextMatch(text, rule.ExcludePattern, rule.UseRegex))
                    continue;
                return true;
            }
            return false;
        }

        double Knownness(AIrhythmRecommendation item)
        {
            if (knownnessByCandidate.TryGetValue(item, out var known)) return known;
            known = ComputeKnownness(item);
            knownnessByCandidate.Add(item, known);
            return known;
        }

        double ComputeKnownness(AIrhythmRecommendation item)
        {
            var work = item.SeriesKey;
            if (work.Length == 0) return 0.0d;
            if (knownIndex.ContainsExact(work)) return 1.0d;
            if (IsTrackedByKeywordRule(item)) return 1.0d;
            // 録画実績・復旧 — Fuzzy relations depend only on the canonical Work key and this render's captured
            // recording/reservation/interest population, never on an event.
            if (fuzzyKnownnessByWork.TryGetValue(work, out var related)) return related;
            related = knownIndex.Matches(work) ? 0.90d
                : interestIndex.Matches(work) ? 0.85d : 0.0d;
            fuzzyKnownnessByWork.Add(work, related);
            return related;
        }

        var serviceCounts = preferenceReservations.Select(ServiceIdentityOf)
            .Concat(preferenceRecordings.Select(ServiceIdentityOf))
            .Where(x => x.IsValid)
            .GroupBy(x => x)
            .ToDictionary(x => x.Key, x => x.Count());
        var maxServiceCount = Math.Max(1, serviceCounts.Values.DefaultIfEmpty(0).Max());
        var genreCounts = preferenceRecordings.Select(x => RawGenre(CanonicalEvidenceFacts(x, identityContext).GenreKey))
            .Where(x => x.Length > 0)
            .GroupBy(x => x, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        var maxGenreCount = Math.Max(1, genreCounts.Values.DefaultIfEmpty(0).Max());

        double ServiceNovelty(AIrhythmRecommendation item)
        {
            if (item.EventIdentity is null) return 0.50d;
            var service = ServiceIdentityOf(item.EventIdentity);
            if (!service.IsValid || !serviceCounts.TryGetValue(service, out var count)) return 1.0d;
            return Math.Clamp(1.0d - Math.Sqrt((double)count / maxServiceCount), 0.0d, 1.0d);
        }

        double GenreNovelty(AIrhythmRecommendation item)
        {
            var genre = CandidateGenre(item);
            if (genre.Length == 0 || !genreCounts.TryGetValue(genre, out var count)) return 0.75d;
            return Math.Clamp(1.0d - Math.Sqrt((double)count / maxGenreCount), 0.0d, 1.0d);
        }

        double Plausibility(AIrhythmRecommendation item)
        {
            // 推薦・学習 — The discovery shelves inherit the same continuously assessed
            // evidence as main scoring. Learned preference gains influence with maturity;
            // no binary score/pseudo-confidence floors are inserted here.
            var maturity = Math.Clamp(item.LearnedUserModelMaturity, 0.0d, 1.0d);
            return Math.Clamp(
                item.LearnedUserAffinity * maturity
                + item.EvidenceRelevance * (1.0d - maturity),
                0.0d,
                1.0d);
        }

        (double Knownness, double Novelty, double Plausibility) DiscoveryAxes(AIrhythmRecommendation item)
        {
            if (axesByCandidate.TryGetValue(item, out var axes)) return axes;
            var known = Knownness(item);
            var novelty = Math.Clamp(
                (1.0d - known) * 0.60d
                + ServiceNovelty(item) * 0.20d
                + GenreNovelty(item) * 0.20d,
                0.0d,
                1.0d);
            axes = (known, novelty, Plausibility(item));
            axesByCandidate.Add(item, axes);
            return axes;
        }

        // 録画実績・復旧 — Page-wide learned utility. Shelf semantics remain fixed (time window, replay identity,
        // recovery facts), while candidate ordering is learned from persisted behavior. The set-level selector
        // gives each shelf its own objective, and already-selected semantic neighbours reduce the marginal value
        // of another near-duplicate card. This is a generic Work/Genre/Terms/Service distance model, not a
        // title/category IF tree.
        double LearnedFit(AIrhythmRecommendation item)
        {
            var maturity = Math.Clamp(item.LearnedUserModelMaturity, 0.0d, 1.0d);
            var populationFit = item.PopulationFit;
            return Math.Clamp(
                item.LearnedUserAffinity * maturity
                + populationFit * (1.0d - maturity),
                0.0d,
                1.0d);
        }

        double TonightObjective(AIrhythmRecommendation item)
        {
            var hours = Math.Max(0.0d, (item.Start - now).TotalHours);
            var immediacy = Math.Exp(-hours / 6.0d);
            return Math.Clamp(
                LearnedFit(item) * 0.70d
                + Plausibility(item) * 0.20d
                + immediacy * 0.10d,
                0.0d,
                1.0d);
        }

        double ReplayObjective(AIrhythmRecommendation item)
        {
            var axes = DiscoveryAxes(item);
            return Math.Clamp(
                LearnedFit(item) * 0.55d
                + axes.Plausibility * 0.25d
                + axes.Novelty * 0.20d,
                0.0d,
                1.0d);
        }

        double FirstSeenObjective(AIrhythmRecommendation item)
        {
            var axes = DiscoveryAxes(item);
            return Math.Clamp(
                axes.Plausibility * 0.55d
                + axes.Novelty * 0.30d
                + LearnedFit(item) * 0.15d,
                0.0d,
                1.0d);
        }

        double SurpriseObjective(AIrhythmRecommendation item)
        {
            var axes = DiscoveryAxes(item);
            var balancedDiscovery = Math.Min(axes.Novelty, axes.Plausibility);
            return Math.Clamp(
                balancedDiscovery * 0.50d
                + axes.Novelty * 0.25d
                + axes.Plausibility * 0.25d,
                0.0d,
                1.0d);
        }

        var semanticKeys = new Dictionary<AIrhythmRecommendation, string>(ReferenceEqualityComparer.Instance);
        string SemanticCacheKey(AIrhythmRecommendation item)
        {
            if (semanticKeys.TryGetValue(item, out var key)) return key;
            return semanticKeys[item] = item.EventIdentity is not null
                ? $"{item.EventIdentity.NetworkId}:{item.EventIdentity.TransportStreamId}:{item.EventIdentity.ServiceId}:{item.EventIdentity.EventNumber}:{item.EventIdentity.Start.UtcDateTime.Ticks}"
                : $"{item.SeriesKey}|{item.ServiceName}|{item.Start.UtcDateTime.Ticks}|{item.Title}";
        }

        // The same canonical genre is shared by novelty, semantic distance and diagnostics.
        // A reference-keyed render cache avoids creating an additional semantic key on each greedy round.
        var candidateGenres = new Dictionary<AIrhythmRecommendation, string>(ReferenceEqualityComparer.Instance);
        string CandidateGenre(AIrhythmRecommendation item)
        {
            if (candidateGenres.TryGetValue(item, out var genre)) return genre;
            genre = RawGenre(item.Genre);
            candidateGenres.Add(item, genre);
            return genre;
        }
        var semanticCache = new Dictionary<string, (string Work, string Genre, string Service, HashSet<string> Terms)>(StringComparer.Ordinal);
        (string Work, string Genre, string Service, HashSet<string> Terms) SemanticFeatures(AIrhythmRecommendation item)
        {
            var key = SemanticCacheKey(item);
            if (semanticCache.TryGetValue(key, out var cached))
                return cached;
            var features = (
                Work: item.SeriesKey ?? string.Empty,
                Genre: CandidateGenre(item),
                Service: (item.ServiceName ?? string.Empty).Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant(),
                Terms: Tokens($"{item.SeriesKey} {AiredTitleEvidenceText(item.Title)}").Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase));
            semanticCache[key] = features;
            return features;
        }

        double SemanticSimilarity(AIrhythmRecommendation left, AIrhythmRecommendation right)
        {
            if (ReferenceEquals(left, right)) return 1.0d;
            if (left.EventIdentity is not null && right.EventIdentity is not null && left.EventIdentity.Equals(right.EventIdentity))
                return 1.0d;

            var a = SemanticFeatures(left);
            var b = SemanticFeatures(right);
            var similarity = 0.0d;
            if (a.Work.Length > 0 && b.Work.Length > 0)
            {
                if (string.Equals(a.Work, b.Work, StringComparison.OrdinalIgnoreCase)) similarity += 0.58d;
                else if (WorkMatches(a.Work, b.Work)) similarity += 0.42d;
            }
            if (a.Genre.Length > 0 && b.Genre.Length > 0 && GenreMatches(a.Genre, b.Genre)) similarity += 0.16d;
            if (a.Service.Length > 0 && string.Equals(a.Service, b.Service, StringComparison.OrdinalIgnoreCase)) similarity += 0.08d;

            if (a.Terms.Count > 0 && b.Terms.Count > 0)
            {
                var smaller = a.Terms.Count <= b.Terms.Count ? a.Terms : b.Terms;
                var larger = ReferenceEquals(smaller, a.Terms) ? b.Terms : a.Terms;
                var intersection = 0;
                foreach (var term in smaller)
                    if (larger.Contains(term)) intersection++;
                var union = a.Terms.Count + b.Terms.Count - intersection;
                if (union > 0) similarity += 0.30d * ((double)intersection / union);
            }
            return Math.Clamp(similarity, 0.0d, 1.0d);
        }

        var selectedEvents = new HashSet<AIrhythmEventIdentity>();
        var pageLearnedSelections = new List<AIrhythmRecommendation>(24);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var setSelectionDiagnostics = new List<(string Shelf, AIrhythmRecommendation Item, double BaseUtility, double ShelfSimilarity, double PageSimilarity, double MarginalUtility)>();
#endif

        AIrhythmRecommendation[] SelectLearnedSet(
            string shelf,
            IEnumerable<AIrhythmRecommendation> source,
            Func<AIrhythmRecommendation, double> objective,
            int count)
        {
            var remaining = source
                .GroupBy(SemanticCacheKey, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            var selected = new List<AIrhythmRecommendation>(count);
            // 作品識別 — Objectives are pure within a render. Retain one result per candidate instead of recalculating
            // its Work/rule/novelty projection at every greedy round. Use the recommendation reference itself as the
            // key. An inferred ToDictionary key can widen to nullable object through the comparer, producing
            // CS8714/CS8621 and losing the declared model type.
            var baseUtilities = new Dictionary<AIrhythmRecommendation, double>(
                remaining.Count, ReferenceEqualityComparer.Instance);
            foreach (var candidate in remaining)
                baseUtilities.Add(candidate, objective(candidate));
            var shelfMaxSimilarities = new Dictionary<AIrhythmRecommendation, double>(ReferenceEqualityComparer.Instance);
            var pageMaxSimilarities = new Dictionary<AIrhythmRecommendation, double>(ReferenceEqualityComparer.Instance);
            foreach (var candidate in remaining)
            {
                var maximum = 0.0d;
                foreach (var previous in pageLearnedSelections)
                    maximum = Math.Max(maximum, SemanticSimilarity(candidate, previous));
                pageMaxSimilarities.Add(candidate, maximum);
            }
            var maturity = remaining.Select(x => x.LearnedUserModelMaturity).DefaultIfEmpty(0.0d).Average();
            // Selection uses the established shelf and page semantic-distance objectives.
            // Genre is measured from the canonical source but is not an artificial quota or multiplier.
            var shelfRedundancyWeight = 0.20d + 0.25d * Math.Clamp(maturity, 0.0d, 1.0d);
            var pageRedundancyWeight = 0.08d + 0.17d * Math.Clamp(maturity, 0.0d, 1.0d);

            while (selected.Count < count && remaining.Count > 0)
            {
                var ranked = remaining
                    .Where(candidate => candidate.EventIdentity is null || !selectedEvents.Contains(candidate.EventIdentity))
                    .Select(candidate =>
                    {
                        var baseUtility = baseUtilities[candidate];
                        var shelfSimilarity = shelfMaxSimilarities.TryGetValue(candidate, out var shelfMax) ? shelfMax : 0.0d;
                        var pageSimilarity = pageMaxSimilarities[candidate];
                        var marginal = baseUtility
                            * (1.0d - shelfRedundancyWeight * shelfSimilarity)
                            * (1.0d - pageRedundancyWeight * pageSimilarity);
                        return new { Candidate = candidate, BaseUtility = baseUtility, ShelfSimilarity = shelfSimilarity, PageSimilarity = pageSimilarity, Marginal = marginal };
                    })
                    .OrderByDescending(x => x.Marginal)
                    .ThenByDescending(x => x.BaseUtility)
                    .ThenByDescending(x => x.Candidate.DeviationRawScore)
                    .ThenByDescending(x => x.Candidate.EvidenceConfidence)
                    .ThenBy(x => x.Candidate.Start)
                    .FirstOrDefault();
                if (ranked is null) break;
                selected.Add(ranked.Candidate);
                pageLearnedSelections.Add(ranked.Candidate);
                if (ranked.Candidate.EventIdentity is { } selectedIdentity)
                    selectedEvents.Add(selectedIdentity);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                setSelectionDiagnostics.Add((shelf, ranked.Candidate, ranked.BaseUtility, ranked.ShelfSimilarity, ranked.PageSimilarity, ranked.Marginal));
#endif
                if (selected.Count == count) break;
                remaining.Remove(ranked.Candidate);
                // 処理条件 — The selected card joins both the shelf and the page. Update each remaining candidate's running
                // maximum once. Math.Max preserves the exact greedy similarity objective and original tie-break
                // ordering.
                foreach (var candidate in remaining)
                {
                    var similarity = SemanticSimilarity(candidate, ranked.Candidate);
                    if (!shelfMaxSimilarities.TryGetValue(candidate, out var previousShelf) || similarity > previousShelf)
                        shelfMaxSimilarities[candidate] = similarity;
                    if (similarity > pageMaxSimilarities[candidate])
                        pageMaxSimilarities[candidate] = similarity;
                }
            }
            return selected.ToArray();
        }

        string[] FirstSeenReasons(AIrhythmRecommendation item)
        {
            var reasons = new List<string> { "未録画・未予約・自動追跡外" };
            if (Plausibility(item) >= 0.55d) reasons.Add("好みとの接点が強い新規作品");
            else if (ServiceNovelty(item) >= 0.70d) reasons.Add("普段あまり選ばない局から発見");
            else reasons.Add("好みとの接点を残した新規候補");
            return reasons.ToArray();
        }

        string[] SurpriseReasons(AIrhythmRecommendation item)
        {
            var reasons = new List<string>();
            if (ServiceNovelty(item) >= 0.60d) reasons.Add("普段あまり選ばない局");
            if (GenreNovelty(item) >= 0.60d) reasons.Add("普段少ないジャンル");
            if (reasons.Count == 0) reasons.Add("普段とは違う作品傾向");
            reasons.Add("好みとの接点を残した発見");
            return reasons.Take(2).ToArray();
        }

        // 作品識別 — Discovery uses three independent coordinates: Knownness = whether the user already
        // follows/records/reserves this Work, Novelty = distance from familiar Work/service/genre, Plausibility
        // = local evidence that the candidate can still plausibly fit. These coordinates affect only discovery
        // shelf selection and never preference learning.
        var discoveryAxisRows = recommendations
            .Select(item => new { Item = item, Axes = DiscoveryAxes(item), RuleTracked = IsTrackedByKeywordRule(item) })
            .ToArray();

        // 処理条件 — Selection order is intentional: the imminent shelf claims the strongest current-context
        // candidates first, then replay/discovery shelves maximize additional information value instead of
        // repeating the same semantic neighbourhood elsewhere on the page.
        var tonightWindow = GetRecommendationTimeWindow(now, RecommendationTimeIntent.Tonight);
        var tonight = SelectLearnedSet(
            "tonight",
            recommendations.Where(x => tonightWindow.Contains(x.Start)),
            TonightObjective,
            6);

        var replayPool = recommendations.Where(x =>
        {
            var e = EventOf(x);
            var text = $"{x.Title} {e?.Summary} {e?.Detail}";
            var title = x.SeriesKey;
            return ContainsAny(text, "[再]", "【再】", "再放送", "アンコール", "一挙", "リピート")
                && !reserved.Contains(title) && !recorded.Contains(title);
        });
        var replayFinds = SelectLearnedSet("replay", replayPool, ReplayObjective, 6);

        // 推薦・学習 — Build() already applied the canonical promotional-only role to the recommendation input before
        // selecting any shelf. Recaps and replays remain eligible; the broader scored population remains
        // available for user search.
        var firstSeenPool = discoveryAxisRows
            .Where(x => x.Axes.Knownness == 0.0d)
            .Select(x => x.Item)
            .ToArray();
        var firstSeenItems = SelectLearnedSet("first_seen", firstSeenPool, FirstSeenObjective, 6);
        var firstSeen = firstSeenItems
            .Select(item => item with { Reasons = FirstSeenReasons(item) })
            .ToArray();
        var firstSeenIdentities = firstSeenItems
            .Select(x => x.EventIdentity)
            .Where(x => x is not null)
            .ToHashSet();

        var surprisePool = discoveryAxisRows
            .Where(x => x.Item.EventIdentity is null || !firstSeenIdentities.Contains(x.Item.EventIdentity))
            .Where(x => x.Axes.Knownness < 1.0d)
            .Select(x => x.Item)
            .ToArray();
        var surpriseItems = SelectLearnedSet("surprise", surprisePool, SurpriseObjective, 6);
        var surprise = surpriseItems
            .Select(item => item with { Reasons = SurpriseReasons(item) })
            .ToArray();

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var ruleTrackedCount = discoveryAxisRows.Count(x => x.RuleTracked);
        var highKnownCount = discoveryAxisRows.Count(x => x.Axes.Knownness >= 0.85d);
        AIrhythmDataState.WriteDeveloperLog(
            $"DISCOVERY_MODEL_SUMMARY candidates={discoveryAxisRows.Length} keywordRules={snapshot.KeywordRules.Count} ruleTracked={ruleTrackedCount} highKnown={highKnownCount} firstSeen={firstSeen.Length} surprise={surprise.Length} axes=knownness+novelty+learned_plausibility userModel=behavior_persisted_maturity_blend selector=set_level_semantic_diversity feedbackToPreference=False renderingDoesNotTeach=True layoutMutation=False");
        foreach (var item in firstSeenItems.Concat(surpriseItems).Take(12))
        {
            var axes = DiscoveryAxes(item);
            AIrhythmDataState.WriteDeveloperLog(
                $"DISCOVERY_MODEL_SAMPLE shelf={(firstSeenItems.Contains(item) ? "first_seen" : "surprise")} work={item.SeriesKey} knownness={axes.Knownness:0.000} novelty={axes.Novelty:0.000} plausibility={axes.Plausibility:0.000} learnedAffinity={item.LearnedUserAffinity:0.000} modelAdjustment={item.LearnedUserModelAdjustment:0.000} modelMaturity={item.LearnedUserModelMaturity:0.000} serviceNovelty={ServiceNovelty(item):0.000} genreNovelty={GenreNovelty(item):0.000} ruleTracked={IsTrackedByKeywordRule(item)} score={item.Score} rawScore={item.RawScore}");
        }

        // 保存・読込 — Evaluate the actual 24 shelf selections, not a second synthetic candidate ranking.
        // Developer-only: never changes selection, preferences, or persistent storage.
        var qualityShelves = new (string Name, IReadOnlyList<AIrhythmRecommendation> Items)[]
        {
            ("tonight", tonight), ("replay", replayFinds),
            ("first_seen", firstSeen), ("surprise", surprise)
        };
        var qualityTotal = 0;
        var qualityNoReasons = 0;
        var qualityRepeatedWorks = 0;
        var qualityConfidenceSum = 0.0d;
        var qualityRelevanceSum = 0.0d;
        var qualitySeenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in qualityShelves)
        {
            var shelfConfidence = 0.0d;
            var shelfRelevance = 0.0d;
            foreach (var item in group.Items)
            {
                var axes = DiscoveryAxes(item);
                if (item.Reasons.Count == 0) qualityNoReasons++;
                if (!string.IsNullOrWhiteSpace(item.SeriesKey) && !qualitySeenKeys.Add(item.SeriesKey)) qualityRepeatedWorks++;
                qualityTotal++;
                shelfConfidence += item.EvidenceConfidence;
                shelfRelevance += item.EvidenceRelevance;
                qualityConfidenceSum += item.EvidenceConfidence;
                qualityRelevanceSum += item.EvidenceRelevance;
                AIrhythmDataState.WriteDeveloperLog(
                    $"RECOMMENDATION_QUALITY_SAMPLE shelf={group.Name} station={item.ServiceName} title={item.Title} start={item.Start:yyyy-MM-ddTHH:mm:sszzz} work={item.SeriesKey} knownness={axes.Knownness:0.000} novelty={axes.Novelty:0.000} plausibility={axes.Plausibility:0.000} evidenceConfidence={item.EvidenceConfidence:0.000} evidenceRelevance={item.EvidenceRelevance:0.000} affinity={item.LearnedUserAffinity:0.000} score={item.Score} populationFit={item.PopulationFit:R} reasons=[{string.Join(" / ", item.Reasons.Take(2))}] observationOnly=True");
            }
            AIrhythmDataState.WriteDeveloperLog(
                $"RECOMMENDATION_QUALITY_SHELF shelf={group.Name} selected={group.Items.Count} meanConfidence={(group.Items.Count == 0 ? 0.0d : shelfConfidence / group.Items.Count):0.000} meanRelevance={(group.Items.Count == 0 ? 0.0d : shelfRelevance / group.Items.Count):0.000} model=continuous_evidence_actual_cards observationOnly=True");
        }
        AIrhythmDataState.WriteDeveloperLog(
            $"RECOMMENDATION_QUALITY_SUMMARY selected={qualityTotal} uniqueWorks={qualitySeenKeys.Count} repeatedWorks={qualityRepeatedWorks} missingCardReasons={qualityNoReasons} meanConfidence={(qualityTotal == 0 ? 0.0d : qualityConfidenceSum / qualityTotal):0.000} meanRelevance={(qualityTotal == 0 ? 0.0d : qualityRelevanceSum / qualityTotal):0.000} criteria=behavioral_confidence_without_discovery_quality_threshold outcome=requires_human_relevance_review scoreMutation=False storageMutation=False");
        var learnedPage = pageLearnedSelections.ToArray();
        var pairSimilarities = new List<double>();
        for (var i = 0; i < learnedPage.Length; i++)
        for (var j = i + 1; j < learnedPage.Length; j++)
            pairSimilarities.Add(SemanticSimilarity(learnedPage[i], learnedPage[j]));
        var uniquePageWorks = learnedPage.Select(x => x.SeriesKey).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var uniquePageGenres = learnedPage.Select(CandidateGenre).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).Count();
        var uniquePageServices = learnedPage.Select(x => x.ServiceName).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        AIrhythmDataState.WriteDeveloperLog(
            $"AI_PAGE_SET_MODEL_SUMMARY selected={learnedPage.Length} uniqueWorks={uniquePageWorks} uniqueGenres={uniquePageGenres} uniqueServices={uniquePageServices} meanPairSimilarity={pairSimilarities.DefaultIfEmpty(0.0d).Average():0.000} maxPairSimilarity={pairSimilarities.DefaultIfEmpty(0.0d).Max():0.000} meanLearnedAffinity={learnedPage.Select(x => x.LearnedUserAffinity).DefaultIfEmpty(0.0d).Average():0.000} objective=shelf_specific_learned_utility_x_semantic_marginal_value features=work+genre+terms+service modelMaturity={learnedPage.Select(x => x.LearnedUserModelMaturity).DefaultIfEmpty(0.0d).Max():0.000} renderingDoesNotTeach=True titleSpecificRules=False");
        foreach (var row in setSelectionDiagnostics)
            AIrhythmDataState.WriteDeveloperLog(
                $"AI_PAGE_SET_MODEL_SAMPLE shelf={row.Shelf} work={row.Item.SeriesKey} baseUtility={row.BaseUtility:0.000} shelfSimilarity={row.ShelfSimilarity:0.000} pageSimilarity={row.PageSimilarity:0.000} marginalUtility={row.MarginalUtility:0.000} learnedAffinity={row.Item.LearnedUserAffinity:0.000} maturity={row.Item.LearnedUserModelMaturity:0.000}");

        AIrhythmDataState.WriteDeveloperLog(
            $"AI_PAGE_SHELF_MODEL_SUMMARY activeOwner=factual_runtime tonightOwner=learned_set_model recoveryOwner=factual_recording_recovery replayOwner=learned_set_model firstSeenOwner=learned_set_model surpriseOwner=learned_set_model modelObservations={recommendations.Select(x => x.LearnedUserModelMaturity).DefaultIfEmpty(0.0d).Max():0.000} shelfObjectives=tonight_context,replay_value,first_seen_discovery,surprise_balance pageDiversity=True renderingDoesNotTeach=True titleSpecificRules=False layoutMutation=False");
        foreach (var item in tonight.Take(6))
            AIrhythmDataState.WriteDeveloperLog($"AI_PAGE_SHELF_MODEL_SAMPLE shelf=tonight work={item.SeriesKey} learnedFit={LearnedFit(item):0.000} shelfUtility={TonightObjective(item):0.000} learnedAffinity={item.LearnedUserAffinity:0.000} modelAdjustment={item.LearnedUserModelAdjustment:0.000} maturity={item.LearnedUserModelMaturity:0.000}");
        foreach (var item in replayFinds.Take(6))
            AIrhythmDataState.WriteDeveloperLog($"AI_PAGE_SHELF_MODEL_SAMPLE shelf=replay work={item.SeriesKey} learnedFit={LearnedFit(item):0.000} shelfUtility={ReplayObjective(item):0.000} learnedAffinity={item.LearnedUserAffinity:0.000} modelAdjustment={item.LearnedUserModelAdjustment:0.000} maturity={item.LearnedUserModelMaturity:0.000}");
#endif
        string Shelf(string css, string icon, string title, string subtitle, IReadOnlyList<AIrhythmRecommendation> items, bool showScore = false, bool recovery = false)
        {
            var anchor = recovery ? " id='recoveryShelf'" : string.Empty;
            if (items.Count == 0)
                return $"<section class='discovery-shelf discovery-shelf-empty {css}'{anchor}><div class='shelf-title'><span class='shelf-accent' aria-hidden='true'></span><div><h3>{AIrhythmHtml.Encode(title)}</h3><p>{AIrhythmHtml.Encode(subtitle)}</p></div></div><div class='shelf-empty'>現在候補はありません</div></section>";
            var offset = 0;
            var paging = string.Empty;
            IEnumerable<AIrhythmRecommendation> visible = items;
            if (recovery)
            {
                context.RequestQuery.TryGetValue("recoveryPage", out var requestedPage);
                var page = RecoveryPageBounds(items.Count, requestedPage);
                offset = page.Offset;
                visible = items.Skip(page.Offset).Take(page.Count);
                if (page.PageCount > 1)
                {
                    var search = context.RequestQuery.TryGetValue("rhythm", out var rhythm)
                        && !string.IsNullOrWhiteSpace(rhythm) ? "&amp;rhythm=" + Uri.EscapeDataString(rhythm) : string.Empty;
                    string PageLink(int target, string label, bool enabled) => enabled
                        ? $"<a class='recovery-page-link' href='/plugin/{AIrhythmIdentity.Route}?recoveryPage={target}{search}#recoveryShelf'>{label}</a>"
                        : $"<span class='recovery-page-link recovery-page-disabled' aria-disabled='true'>{label}</span>";
                    paging = $"<nav class='recovery-pages' aria-label='取り直し候補のページ切替'>{PageLink(page.Page - 1, "前へ", page.Page > 1)}<span>全{items.Count}件　{page.Page} / {page.PageCount}ページ</span>{PageLink(page.Page + 1, "次へ", page.Page < page.PageCount)}</nav>";
                }
            }
            var cards = string.Join(string.Empty, visible.Select((x, index) =>
            {
                var scoreHtml = showScore ? $"<b>{x.Score}</b>" : string.Empty;
                return $"<article class='spark-card'><div class='spark-rank'>{offset + index + 1}</div><div class='spark-body'>{ProgramTitleElement("strong", x.Title)}<span>{AIrhythmHtml.Encode(x.ServiceName)}・{x.Start:MM/dd HH:mm}</span><p>{AIrhythmHtml.Encode(x.Reasons.Count > 0 ? string.Join("・", x.Reasons.Take(2)) : "あなたの傾向から発見")}</p>{ReserveButton(context, x, snapshot, true, recovery)}</div>{scoreHtml}</article>";
            }));
            return $"<section class='discovery-shelf {css}'{anchor}><div class='shelf-title'><span class='shelf-accent' aria-hidden='true'></span><div><h3>{AIrhythmHtml.Encode(title)}</h3><p>{AIrhythmHtml.Encode(subtitle)}</p></div></div><div class='spark-grid'>{cards}</div>{paging}</section>";
        }

        var active = snapshot.Advanced.ActiveRecordings
            .Select(x => new AIrhythmRecommendation(x.ProgramTitle, x.ServiceName, string.Empty, "録画中", x.Start, 0, new[] { $"{x.TunerName}で録画中", $"終了予定 {x.ScheduledEnd:HH:mm}" }, CanonicalWorkKey(x.ProgramTitle, new AIrhythmServiceIdentity(x.NetworkId, x.TransportStreamId, x.ServiceId), identityContext, x.Start), null))
            .Take(6).ToArray();

        var scoredByEvent = new Dictionary<AIrhythmEventIdentity, AIrhythmRecommendation>();
        foreach (var recommendation in allRecommendations)
            if (recommendation.EventIdentity is { } scoredIdentity)
                scoredByEvent.TryAdd(scoredIdentity, recommendation);
        var candidateMatches = new Dictionary<AIrhythmRecoveryBroadcastIdentity,
            (AIrhythmRecommendation Item, TvAirRecordingHistoryDto Source, DateTimeOffset BroadcastStart,
                bool Failure, long Severity)>();
        var plan = ApplySharedIdentity(snapshot.RecoveryPlan ?? RecoveryProjection.Empty, identityContext, now);
        foreach (var offer in plan.Offers)
        {
            var eventRow = offer.Event;
            if (eventRow.Start <= now) continue;
            var identity = offer.Identity;
            var issue = offer.Issue;
            var eventIdentity = EventIdentityOf(eventRow);
            // A scored presentation may be reused, but is never required for factual recovery.
            var item = scoredByEvent.TryGetValue(eventIdentity, out var scored)
                ? scored : new AIrhythmRecommendation(eventRow.Title, eventRow.ServiceName,
                    string.Empty, CanonicalEvidenceFacts(eventRow, identityContext).GenreKey, eventRow.Start, 0, Array.Empty<string>(),
                    identity.Work, eventIdentity);
            var match = (Item: item, Source: issue.Source, BroadcastStart: issue.BroadcastStart,
                Failure: issue.Failure, Severity: issue.Severity);
            // One earliest re-airing per unresolved content identity; all distinct candidates remain reachable.
            if (!candidateMatches.TryGetValue(identity, out var previous)
                || item.Start < previous.Item.Start)
                candidateMatches[identity] = match;
        }
        var selectedRecovery = candidateMatches.Values
            .OrderByDescending(x => x.Failure)
            .ThenByDescending(x => x.Severity)
            .ThenBy(x => x.Item.Start)
            .ThenBy(x => x.Item.ServiceName, StringComparer.Ordinal)
            .ThenBy(x => x.Item.Title, StringComparer.Ordinal)
            .DistinctBy(x => x.Item.EventIdentity)
            .ToArray();
        var recovery = selectedRecovery
            .Select(x => x.Item with { Reasons = x.Failure
                ? new[] { "録画できなかった番組", "同じ内容を取り直せる候補" }
                : new[] { "録画品質に問題があった番組", "同じ内容を取り直せる候補" } })
            .ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.RequestQuery.TryGetValue("recoveryPage", out var diagnosticPageRequest);
        var diagnosticPage = RecoveryPageBounds(recovery.Length, diagnosticPageRequest);
        AIrhythmDataState.WriteDeveloperLog(
            $"RECOVERY_SHELF_VERIFICATION history={snapshot.RecoveryHistory.Count} unresolved={plan.Unresolved}"
            + $" identityDeferred={plan.Deferred} cleanReplacement={plan.Resolved} candidateMatches={candidateMatches.Count} selected={recovery.Length} visible={diagnosticPage.Count} page={diagnosticPage.Page}/{diagnosticPage.PageCount}"
            + " policy=recording_evidence_before_epg any_verified_clean_resolves later_broadcast_only fuzzyWork=False learningMutation=False storageMutation=False reservationMutation=False");
        foreach (var row in selectedRecovery.Skip(diagnosticPage.Offset).Take(diagnosticPage.Count))
            AIrhythmDataState.WriteDeveloperLog(
                $"RECOVERY_SHELF_MATCH sourceStation={row.Source.ServiceName} sourceProgramme={row.Source.ProgramTitle}"
                + $" sourceStart={row.BroadcastStart:yyyy-MM-dd HH:mm} candidateStation={row.Item.ServiceName}"
                + $" candidateProgramme={row.Item.Title} candidateStart={row.Item.Start:yyyy-MM-dd HH:mm}"
                + $" cause={(row.Failure ? "failed" : "quality")} range={AIrhythmDataState.ReadRecoveryRange(row.Item.Title).HasValue} evidence=verified_offer");
#endif

        return string.Concat(
            "<div class='discovery-group-heading'><strong>今</strong><span>録画中のもの、今夜の候補</span></div>",
            Shelf("shelf-active", "REC", "いま録画中", "現在進行中の録画セッション", active),
            Shelf("shelf-tonight", "✦", "今夜のおすすめ", "夜6時から翌朝4時までの候補", tonight),
            "<div class='discovery-group-heading'><strong>もう一度</strong><span>再放送や、録画し直せる候補</span></div>",
            Shelf("shelf-recovery", "FIX", "取り直し候補", "録画できなかった、または品質に問題があった放送回", recovery, recovery: true),
            Shelf("shelf-replay", "↻", "再放送を見つける", "未予約・未録画の再放送候補", replayFinds),
            "<div class='discovery-group-heading'><strong>発見</strong><span>まだ録画していない作品や、いつもと少し違う候補</span></div>",
            Shelf("shelf-first-seen", "NEW", "はじめて見る作品", "未録画・未予約・自動追跡外から見つけた候補", firstSeen),
            Shelf("shelf-surprise", "!", "いつもと違う発見", "普段と違うが好みとの接点がある候補", surprise));
    }


}
