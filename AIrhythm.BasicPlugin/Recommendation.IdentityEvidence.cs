namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmRecommendationEngine
{
    internal static AIrhythmEvidenceIdentityContext BuildEvidenceIdentityContext(AIrhythmRuntimeSnapshot snapshot,
        IReadOnlyList<string>? persistedTitles = null,
        IReadOnlyDictionary<string, AIrhythmNormalizationPromotionEntry>? persistedPromotions = null)
    {
        var epgNumeric = BuildNumericParenthesizedLocalSequenceValuesByService(snapshot.Events);
        var numericEvidence = BuildNumericParenthesizedEvidenceValuesByService(snapshot);
        // 録画実績・復旧 — The EPG is a moving window. Successful recordings and established reservations are
        // independent historical corroboration of a title sequence across all broadcasts. Retain both evidence sets
        // before resolving any Work identity; neither changes the fact count.
        var numeric = MergeNumericWorkSequenceEvidence(epgNumeric, numericEvidence);
        var aliases = BuildLocalWorkAliases(snapshot, numeric);
        var externalCanonicalTitles = AIrhythmDataState.GetExternalPreEvaluationCanonicalTitles();
        var normalizationPromotions = persistedPromotions ?? AIrhythmDataState.GetNormalizationPromotions();
        var context = new AIrhythmEvidenceIdentityContext(numeric, numericEvidence, aliases, externalCanonicalTitles, normalizationPromotions);
        // Learn descriptive text roles from independent current EPG examples.
        // Every caller of CanonicalWorkKey shares this one assessed snapshot.
        var observedTitles = persistedTitles ?? AIrhythmDataState.GetNormalizationLearnerObservedTitles();
        context.QuoteRoles = QuoteRoleModel.Learn(snapshot.Events.Select(row => row.Title ?? string.Empty)
            .Concat(observedTitles).Concat(QuoteRoleModel.RecordingTitles(snapshot.History)));
        context.QuotedDescriptionRoles = LearnQuotedDescriptionRoles(snapshot.Events.Select(x => x.Title ?? string.Empty)
            .Concat(observedTitles));
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        AIrhythmDataState.WriteDeveloperLog($"QUOTED_DESCRIPTION_ROLE_LEARNING result=ASSESSED independentDescriptions={context.QuotedDescriptionRoles.IndependentDescriptionWorks} independentContinuations={context.QuotedDescriptionRoles.IndependentContinuationWorks} supportedUnpunctuated={context.QuotedDescriptionRoles.SupportsUnpunctuatedDescription} model=snapshot_corpus_structural_role_evidence training=independent_work_families source=epg_plus_cross_day_title_memory memory=independent_work_hash_v1 storageMutation=learning_evidence_only");
#endif
        return context;
    }

    // The broadcast form and explicit genre depend on the immutable on-air title alone.
    // Evidence or preference state must never be part of this per-snapshot cache.
    internal readonly record struct BroadcastTitleEvidence(
        AIrhythmDerivedProgramRelation Relation, string ExplicitGenre, string Form);

    private static BroadcastTitleEvidence TitleEvidence(string? title, AIrhythmEvidenceIdentityContext context)
    {
        var key = title ?? string.Empty;
        if (context.BroadcastTitles.TryGetValue(key, out var existing))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.BroadcastTitleHits++;
#endif
            return existing;
        }
        // Keep the existing canonical parser and precedence intact. Only the repeated
        // result is shared. The genre field always belongs to the individual airing.
        var evidence = GetTitleOnlyBroadcastEvidence(key);
        context.BroadcastTitles.Add(key, evidence);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.BroadcastTitleMisses++;
#endif
        return evidence;
    }

    private static string HistoricalGenreFormCached(string? title, string? sourceGenre,
        AIrhythmEvidenceIdentityContext context)
        => HistoricalGenreFormFromForm(TitleEvidence(title, context).Form, sourceGenre);

    private static string HistoricalGenreFormFromForm(string form, string? sourceGenre)
    {
        if (form == "promotion") return "promotion";
        if (form == "drama") return "ordinary";
        if (form == "film" || IsFilmGenre(sourceGenre)) return "film";
        if (form != "drama" && RawGenre(sourceGenre) is ("ニュース/報道" or "ドキュメンタリー/教養"))
            return "factual";
        return "ordinary"; // Ordinary and explicitly marked drama are the same narrative form.
    }

    private static readonly AIrhythmTitleTransformCache<string, BroadcastTitleEvidence> BroadcastTitleEvidenceCache = new();

    private static BroadcastTitleEvidence GetTitleOnlyBroadcastEvidence(string title)
        => BroadcastTitleEvidenceCache.GetOrAdd(title, title.Length, static text =>
        {
            var relation = ClassifyDerivedProgramRelation(text);
            var explicitGenre = relation == AIrhythmDerivedProgramRelation.Promo
                ? string.Empty : ExplicitProgrammeGenre(text);
            return new BroadcastTitleEvidence(relation, explicitGenre, BroadcastFormFromEvidence(relation, explicitGenre));
        });

    private static string BroadcastForm(string? title)
        => GetTitleOnlyBroadcastEvidence(title ?? string.Empty).Form;

    private static string BroadcastFormFromEvidence(AIrhythmDerivedProgramRelation relation, string explicitGenre)
        => relation == AIrhythmDerivedProgramRelation.Promo ? "promotion" : explicitGenre switch
        {
            "映画" => "film",
            "ドラマ" => "drama",
            _ => "ordinary"
        };

    // A series boundary is learned only from multiple useful user recordings or
    // reservations. Apply that same verified boundary to current EPG titles whose
    // editorial episode subtitles or cast credits differ from the stored titles.
    // EPG repetition alone cannot establish a series, and an explicit film/promo
    // must never borrow the identity of the underlying broadcast series.
    private static bool HasAliasTarget(AIrhythmEvidenceIdentityContext context, AIrhythmServiceIdentity service, string work)
        => context.AliasTargets.Contains(work);

    private static bool TryResolveEvidenceBackedSeriesWork(
        string analysisTitle, AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context, out string work)
    {
        work = string.Empty;
        if (context.WorkAliases.Count == 0
            || (!analysisTitle.Contains('～') && !analysisTitle.Contains('〜') && !analysisTitle.Contains('~')))
            return false;
        var normalized = analysisTitle.Normalize(NormalizationForm.FormKC);
        var frame = FixedRegex.Match(normalized,
            @"^(?<series>.+?)[～~〜][^～~〜]{3,100}(?:[～~〜](?:\s+.*)?|$)");
        if (!frame.Success) return false;
        var series = EvidenceSeriesKey(frame.Groups["series"].Value);
        if (series.Length < 6) return false;
        // The complete series name must already be corroborated as a Work by
        // multiple user facts. A prefix alone is insufficient.
        if (!HasAliasTarget(context, service, series))
            return false;
        var titleEvidence = TitleEvidence(analysisTitle, context);
        if (titleEvidence.Relation == AIrhythmDerivedProgramRelation.Promo
            || string.Equals(titleEvidence.ExplicitGenre, "映画", StringComparison.Ordinal))
            return false;
        work = series;
        return true;
    }

    // Production labels and format tags are evidence about THIS broadcast, not an
    // assumed genre of all broadcasts sharing the canonical work name.
    private static string ExplicitProgrammeGenre(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var normalized = title.Normalize(NormalizationForm.FormKC).Trim();
        if (ClassifyDerivedProgramRelation(normalized) == AIrhythmDerivedProgramRelation.Promo)
            return string.Empty;
        if (FixedRegex.IsMatch(normalized, @"^(?:\[[^\]]{1,8}\]\s*)*\[映\]", RegexOptions.IgnoreCase))
            return "映画";
        var parts = ParseCanonicalTitleParts(normalized, alreadyNormalized: true);
        if (string.Equals(parts.ContentType, "映画", StringComparison.OrdinalIgnoreCase))
            return "映画";
        if (string.Equals(parts.ContentType, "ドラマ", StringComparison.OrdinalIgnoreCase))
            return "ドラマ";
        if (FixedRegex.IsMatch(normalized, @"^(?:\[[^\]]{1,8}\]\s*)*(?:(?:【ドラマ】)|(?:連続|テレビ|TV|韓国|中国|海外|時代|夜|朝)ドラマ)(?:\s|[「『【])", RegexOptions.IgnoreCase))
            return "ドラマ";
        // Broadcast history may omit the cast credits appended to a current EPG
        // title. A framed fictional case together with either cast credits or
        // a serialized investigative-story label is evidence of programme form;
        // neither a crime-related word nor a cast name alone is sufficient.
        // Explicit news/documentary labels veto inference from the title frame.
        if (FixedRegex.IsMatch(normalized, @"[～~〜][^～~〜]{2,60}(?:殺人事件|誘拐事件|失踪事件|怪事件|事件)[～~〜]")
            && !FixedRegex.IsMatch(normalized, @"(?:ニュース|報道|ドキュメンタリー|ノンフィクション|実録)", RegexOptions.IgnoreCase)
            && (FixedRegex.IsMatch(normalized, @"出演\s*[:：]\s*\S{2,}")
                || (FixedRegex.IsMatch(normalized, @"(?:事件ファイル|事件簿|捜査ファイル|推理ファイル)")
                    && FixedRegex.IsMatch(normalized, @"[～~〜][^～~〜]{2,60}(?:殺人事件|誘拐事件|失踪事件|怪事件)[～~〜]"))))
            return "ドラマ";
        return string.Empty;
    }

    private static IReadOnlyDictionary<string, int[]> MergeNumericWorkSequenceEvidence(
        IReadOnlyDictionary<string, int[]> epg,
        IReadOnlyDictionary<string, int[]> historical)
    {
        var result = epg.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in historical)
        {
            if (result.TryGetValue(entry.Key, out var previous))
                result[entry.Key] = previous.Concat(entry.Value).Distinct().OrderBy(x => x).ToArray();
            else
                result[entry.Key] = entry.Value;
        }
        return result;
    }

    // 録画実績・復旧 — Pure title transforms are reused across render snapshots. Manual external-evidence refresh
    // invalidates the score snapshot, but it must not force the same title-only normalization and canonical
    // parsing work to allocate again for every EPG row. These caches contain no reservation/history/provider
    // decision state, so reuse cannot change recommendation semantics. The bounded LRU evicts old titles during long-running use.
    private static readonly AIrhythmTitleTransformCache<string, string> SharedExternalPreEvaluationTitleKeys = new();
    private static readonly AIrhythmTitleTransformCache<string, string> SharedEvidenceSeriesKeys = new();

    private static string PreEvaluationTitle(string? title, AIrhythmEvidenceIdentityContext context)
    {
        var raw = NormalizeBroadcastEnvelope((title ?? string.Empty).Trim());
        if (raw.Length == 0)
            return string.Empty;
        // This function changes a title ONLY with independently verified external
        // catalogue evidence. Local grammatical inference must never mark the
        // result as external evidence in CanonicalEvidenceFacts.
        if (IdentifyEdition(raw) is not null) return raw;
        if (context.ExternalCanonicalTitles.Count == 0)
            return raw;
        // The catalogue has a tiny confirmed key set relative to the EPG. Probe it
        // BEFORE invoking title grammar. A key absent from the catalogue cannot
        // change identity, irrespective of broadcast role or learned descriptions.
        var key = ExternalPreEvaluationTitleKey(raw);
        if (key.Length == 0 || !context.ExternalCanonicalTitles.TryGetValue(key, out var canonical)
            || string.IsNullOrWhiteSpace(canonical))
            return raw;
        // 外部情報 — External catalog aliases cannot turn a promotional broadcast into the advertised programme: its
        // derived identity is a local structural fact.
        if (TitleEvidence(raw, context).Relation == AIrhythmDerivedProgramRelation.Promo)
            return raw;
        // 外部情報 — A composite title containing an on-air show and a different show's announcement is not an
        // unambiguous external catalogue alias. This includes evidence confirmed by the local role learner.
        if (!string.Equals(AiredTitleEvidenceText(raw), raw, StringComparison.Ordinal)
            || !string.Equals(InterpretedAiredTitle(raw, context), raw, StringComparison.Ordinal))
            return raw;
        return canonical;
    }

    // Local Work-role evidence is intentionally distinct from external-catalogue
    // canonicalization. The original EPG title stays immutable and local role
    // inference never generates the UsesExternalCanonicalTitle provenance flag.
    private static string InterpretedAiredTitle(string title, AIrhythmEvidenceIdentityContext context)
    {
        if (IdentifyEdition(title) is not null) return title;
        // All consumers share the same title-role classifier. Its evidence is
        // fixed before the snapshot is evaluated. Cache only its immutable
        // title-only projection within this snapshot, never across learner updates.
        if (context.InterpretedAiredTitles.TryGetValue(title, out var cached))
            return cached;
        var interpreted = AiredTitleEvidenceTextCore(title, context.QuotedDescriptionRoles);
        if (context.QuoteRoles.Head(title) is { } body
            && CompactIdentity(interpreted.Normalize(NormalizationForm.FormKC)) == CompactIdentity(body.Normalize(NormalizationForm.FormKC)))
            interpreted = body;
        context.InterpretedAiredTitles.Add(title, interpreted);
        return interpreted;
    }

    internal static string ExternalPreEvaluationTitleKey(string? title)
    {
        if (IdentifyEdition(title) is { } confirmed) return confirmed.Key;
        var source = title ?? string.Empty;
        if (source.Length == 0)
            return string.Empty;
        return SharedExternalPreEvaluationTitleKeys.GetOrAdd(source, source.Length, static text =>
            new string(text.Normalize(NormalizationForm.FormKC)
                .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()));
    }

    private static readonly AIrhythmTitleTransformCache<string, string[]> SharedTitleTokens = new();

    private static string[] TitleTokensCached(string analysisTitle, AIrhythmEvidenceIdentityContext context)
    {
        if (context.TitleTokens.TryGetValue(analysisTitle, out var tokens))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.TitleTokenCacheHits++;
#endif
            return tokens;
        }
        tokens = SharedTitleTokens.GetOrAdd(analysisTitle, analysisTitle.Length, static raw => Tokens(raw).ToArray());
        context.TitleTokens.Add(analysisTitle, tokens);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.TitleTokenCacheMisses++;
#endif
        return tokens;
    }

    private static string PromotionLookupKeyCached(string analysisTitle, AIrhythmEvidenceIdentityContext context)
    {
        if (context.PromotionLookupKeys.TryGetValue(analysisTitle, out var key))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.PromotionKeyCacheHits++;
#endif
            return key;
        }
        key = CompactIdentity(NormalizationLearnerComparableTitle(AiredTitleEvidenceText(analysisTitle)));
        context.PromotionLookupKeys.Add(analysisTitle, key);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.PromotionKeyCacheMisses++;
#endif
        return key;
    }

    private static string LocalWorkKeyCached(
        string? title,
        AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context)
    {
        var source = title ?? string.Empty;
        var cacheKey = source;
        if (context.LocalWorkKeys.TryGetValue(cacheKey, out var cached))
        {
            context.LocalWorkKeyCacheHits++;
            return cached;
        }

        var computed = LocalWorkKey(source, service, context.NumericLocalValuesByService);
        context.LocalWorkKeys[cacheKey] = computed;
        context.LocalWorkKeyCacheMisses++;
        return computed;
    }

    internal static string CanonicalWorkKey(string? title, AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context, DateTimeOffset? airing = null)
    {
        var externalTitle = PreEvaluationTitle(title, context);
        var analysisTitle = InterpretedAiredTitle(externalTitle, context);
        return CanonicalWorkIdentity(analysisTitle, service, context, airing);
    }

    // 録画実績・復旧 — Recordings, reservations, events, and title lookups resolve the same Work identity.
    private static string CanonicalWorkIdentity(
        string analysisTitle,
        AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context,
        DateTimeOffset? airing = null)
    {
        return CanonicalWorkIdentity(analysisTitle, service, context,
            LocalWorkKeyCached(analysisTitle, service, context), airing);
    }

    // 保存・読込 — When canonical facts already computed the service-scoped local key, pass it through. The
    // output cache is limited to this immutable evidence snapshot: it never retains past EPG titles or
    // persists any promoted/alias decision across a refresh.
    private static string CanonicalWorkIdentity(
        string analysisTitle,
        AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context,
        string localWorkKey,
        DateTimeOffset? airing = null)
    {
        if (IdentifyEdition(analysisTitle) is { } confirmed) return confirmed.Key;
        // A title can recur in different calendar years. Do not reuse a cached annual Work
        // resolution from another airing of the same title in this snapshot.
        var resolutionKey = (Title: analysisTitle, AiringYear: airing?.Year ?? 0);
        if (context.CanonicalWorkResolutions.TryGetValue(resolutionKey, out var resolved))
            return resolved;

        // 作品識別 — Promotion broadcasts never borrow the underlying programme's evidence, regardless of saved
        // aliases or learner proposals. Both have different canonical Work identities even when their quoted
        // advertised title matches.
        if (TitleEvidence(analysisTitle, context).Relation == AIrhythmDerivedProgramRelation.Promo)
        {
            context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
            return localWorkKey;
        }

        // 作品識別 — Resolve annual tournament identity before title aliases and persisted
        // normalization promotions. One Work identity is shared by history, learning, discovery,
        // ranking, recommendations and search rather than patched in each consumer.
        if (TryCanonicalTournamentWork(analysisTitle, airing, out var tournamentKey, out _))
        {
            context.CanonicalWorkResolutions[resolutionKey] = tournamentKey;
            return tournamentKey;
        }

        // 作品識別 — The explicit tournament day/part belongs to Event/Part rather than Work. Earlier
        // persisted aliases or learner proposals can still contain the discarded suffix; neither may
        // re-expand a structurally settled Work. Resolve this at the shared Work authority, not in rankings.
        if (MayContainTournamentScheduleSuffix(analysisTitle))
        {
            var scheduleParts = ParseCanonicalTitleParts(analysisTitle);
            if (HasParsedTournamentBroadcastSchedule(scheduleParts)
                && string.Equals(CompactIdentity(scheduleParts.Work), localWorkKey, StringComparison.OrdinalIgnoreCase))
            {
                context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
                return localWorkKey;
            }
        }

        // 作品識別 — The shared Work authority rejects shortened aliases and learned
        // promotions for a complete film or numbered standalone edition. Do this before
        // consulting either source, rather than rewriting a damaged identity in a dashboard.
        if (MustPreserveCompleteWorkIdentity(
                analysisTitle, TitleEvidence(analysisTitle, context).Form == "film"))
        {
            context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
            return localWorkKey;
        }

        // Reuse the same held-out boundary for dashboard, recommendation and future offers.
        // Edition, annual work, film and promotion checks above have precedence.
        if (context.WorkAliases is WorkAliasTable family && family.Boundaries.HasEpisodeEvidence
            && HasRecoverySyntax(analysisTitle) && !family.Disputed.Contains(new(localWorkKey)))
        {
            var proof = family.Boundaries.ResolveEpisode(analysisTitle);
            // A stable complete title blocks shorter learned aliases. It never
            // authorizes replacing a structurally different edition or season.
            if (proof.Validated && proof.Direct && proof.Root == localWorkKey)
                return context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
            if (proof.Validated && !proof.Direct && !family.Roots.Contains(new(localWorkKey))
                && (proof.Root == localWorkKey
                || (localWorkKey.Contains(proof.Root, StringComparison.Ordinal)
                    && (!family.TryGetValue(new(localWorkKey), out var alternate) || alternate == proof.Root))))
                return context.CanonicalWorkResolutions[resolutionKey] = proof.Root;
        }

        if (context.WorkAliases is WorkAliasTable corpus && !corpus.Disputed.Contains(new(localWorkKey))
            && !corpus.Roots.Contains(new(localWorkKey)))
        {
            var literal = corpus.Boundaries.MatchLiteral(analysisTitle);
            if (literal.Validated && localWorkKey.Contains(literal.Root, StringComparison.Ordinal)
                && (!corpus.TryGetValue(new(localWorkKey), out var priorRoot) || priorRoot == literal.Root)
                && (!HasRecoverySyntax(analysisTitle) || !corpus.Boundaries.ResolveEpisode(analysisTitle).Validated))
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                corpus.Boundaries.Decisions.Add(resolutionKey);
#endif
                return context.CanonicalWorkResolutions[resolutionKey] = literal.Root;
            }
        }

        // The same structural Work is checked by evidence aliases, complete-Work
        // protection, and learner promotions. Resolve it lazily once per title
        // resolution instead of allocating separate canonical parses each time.
        CanonicalTitleParts parsed = default;
        var parsedReady = false;
        CanonicalTitleParts ParsedWork()
        {
            if (!parsedReady)
            {
                parsed = ParseCanonicalTitleParts(analysisTitle);
                parsedReady = true;
            }
            return parsed;
        }
        if (NeedsStructuralReview(analysisTitle))
        {
            var structure = ParsedWork();
            if (structure.Episode.Length > 0 || structure.Event.Length > 0 || structure.Stage.Length > 0
                || structure.ContentType == "film" || IsNumberedCompetition(structure.Work))
            {
                context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
                return localWorkKey;
            }
        }

        var settledReady = false;
        var settledWork = false;
        bool SettledCurrentWork()
        {
            if (!settledReady)
            {
                var parts = ParsedWork();
                settledWork = string.Equals(CompactIdentity(parts.Work), localWorkKey, StringComparison.OrdinalIgnoreCase)
                    && HasSettledAiringWorkBoundary(analysisTitle, parts);
                settledReady = true;
            }
            return settledWork;
        }

        var canonical = CanonicalizeLocalWorkKey(localWorkKey, service, context.WorkAliases);
        var familyKey = new AIrhythmLocalWorkAliasKey(localWorkKey);
        if (context.WorkAliases is WorkAliasTable table
            && (table.Disputed.Contains(familyKey) || table.Roots.Contains(familyKey)))
            return context.CanonicalWorkResolutions[resolutionKey] = localWorkKey;
        // A guide entry can consume an observed boundary but cannot add aliases.
        if (canonical == localWorkKey && context.WorkAliases is WorkAliasTable recorded
            && recorded.Boundaries.AttachedHeadline(analysisTitle) is { } projected
            && localWorkKey.Length > projected.Length && localWorkKey.StartsWith(projected, StringComparison.Ordinal))
            return context.CanonicalWorkResolutions[resolutionKey] = projected;
        var evidencedSeriesBoundary = context.WorkAliases is WorkAliasTable supported
            && supported.Supported.Contains(familyKey);
        if (string.Equals(canonical, localWorkKey, StringComparison.OrdinalIgnoreCase)
            && TryResolveEvidenceBackedSeriesWork(analysisTitle, service, context, out var seriesWork))
        {
            canonical = seriesWork;
            evidencedSeriesBoundary = true;
        }
        // 作品識別 — Aliases learned before a structural parser correction may shorten a full Work
        // again. Resolve known on-air boundaries before projecting aliases to any consumer.
        // Ordinary ambiguous work titles retain their evidence-backed aliases unchanged.
        if (canonical.Length < localWorkKey.Length && !evidencedSeriesBoundary)
        {
            if (SettledCurrentWork())
            {
                if (!TryGetRecurringEvidencePrefix(analysisTitle, out var head, out _)
                    || !string.Equals(head, canonical, StringComparison.OrdinalIgnoreCase))
                    canonical = localWorkKey;
            }
        }
        // 作品識別 — Both evidence-backed aliases and learner promotions must respect the identical complete-Work
        // boundary. A learner must not reinstate a shorter prefix that a locally parsed, structurally
        // inseparable work rejected. Parse only when a shortening candidate actually exists.
        bool WouldDiscardCompleteWork(string candidate)
        {
            if (candidate.Length < 3 || candidate.Length >= localWorkKey.Length
                || localWorkKey.Length - candidate.Length < 3
                || !localWorkKey.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
                return false;
            var parts = ParsedWork();
            return string.Equals(CompactIdentity(parts.Work), localWorkKey, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(parts.Episode)
                && string.IsNullOrWhiteSpace(parts.Part)
                && string.IsNullOrWhiteSpace(parts.Subtitle)
                && string.IsNullOrWhiteSpace(parts.Event)
                && string.IsNullOrWhiteSpace(parts.Stage)
                && string.IsNullOrWhiteSpace(parts.BroadcastAttribute);
        }
        // Two distinct selected recordings with a shared strong title boundary establish a
        // recurring programme. Do not veto that evidence with the fallback complete-work rule.
        // Uncorroborated learner-only shortening is still rejected by the same conservative gate.
        var localEvidenceAliasConfirmed = !string.Equals(canonical, localWorkKey, StringComparison.OrdinalIgnoreCase)
            && context.WorkAliases.ContainsKey(new AIrhythmLocalWorkAliasKey(localWorkKey));
        if (!localEvidenceAliasConfirmed && !evidencedSeriesBoundary && WouldDiscardCompleteWork(canonical))
            canonical = localWorkKey;

        var promotionKey = context.NormalizationPromotions.Count == 0
            ? string.Empty
            : PromotionLookupKeyCached(analysisTitle, context);
        if (promotionKey.Length > 0
            && context.NormalizationPromotions.TryGetValue(promotionKey, out var promoted)
            && !string.IsNullOrWhiteSpace(promoted.LearnedWork))
        {
            // 作品識別 — A corroborated parenthesized episode sequence takes precedence. Otherwise a structurally
            // complete Work must not be reduced merely because the learned prefix has survived across observation
            // days.
            var promotionDiscardsSettledWork = false;
            if (promoted.LearnedWork.Length < localWorkKey.Length && !promoted.IndependentFamilyEvidence)
                promotionDiscardsSettledWork = SettledCurrentWork();
            // An independently repeated Work with several distinct broadcast
            // parts may bridge a locally unrecognized suffix. Ordinary promotions still obey
            // the complete-Work veto; explicit films and annual Works were protected above.
            if (!(canonical.Length > 0
                && !string.Equals(canonical, promoted.LearnedWork, StringComparison.OrdinalIgnoreCase)
                && (localEvidenceAliasConfirmed || evidencedSeriesBoundary || IsCorroboratedParenthesizedWorkSequence(
                    analysisTitle, service, context.NumericLocalValuesByService)))
                && (promoted.IndependentFamilyEvidence || !WouldDiscardCompleteWork(promoted.LearnedWork))
                && !promotionDiscardsSettledWork
                && !(promoted.LearnedWork.Length < localWorkKey.Length
                    && localWorkKey.StartsWith(promoted.LearnedWork, StringComparison.OrdinalIgnoreCase)
                    && EditionInTail.IsMatch(localWorkKey[promoted.LearnedWork.Length..])))
                canonical = promoted.LearnedWork;
        }
        // If all leave-one-out tests fail, the proposed cut is a constant
        // fragment. Re-evaluate it from the current corpus on the next snapshot.
        if (canonical != localWorkKey && context.WorkAliases is WorkAliasTable learnedTable
            && learnedTable.Boundaries.Titles.TryGetValue(canonical, out var assessment)
            && assessment.Confirmed == 0)
            canonical = localWorkKey;
        if (canonical != localWorkKey && context.WorkAliases is WorkAliasTable currentTable
            && currentTable.Boundaries.CompetingRoots.Contains(canonical))
            canonical = localWorkKey;
        if (canonical != localWorkKey && SecondaryWork(analysisTitle, canonical))
            canonical = localWorkKey;
        context.CanonicalWorkResolutions[resolutionKey] = canonical;
        return canonical;
    }

    internal static string CanonicalWorkKey(TvAirProgramEventDto item, AIrhythmEvidenceIdentityContext context)
        => CanonicalEvidenceFacts(item, context).WorkKey;

    internal static string CanonicalWorkKey(TvAirReservationDto item, AIrhythmEvidenceIdentityContext context)
        => CanonicalEvidenceFacts(item, context).WorkKey;

    internal static string CanonicalWorkKey(TvAirRecordingHistoryDto item, AIrhythmEvidenceIdentityContext context)
        => CanonicalEvidenceFacts(item, context).WorkKey;

    internal sealed record AIrhythmCanonicalEvidenceFacts(
        string WorkKey,
        string GenreKey,
        AIrhythmServiceIdentity ServiceIdentity,
        int Hour,
        string TimeBand,
        IReadOnlyList<string> Terms,
        bool IsReplay,
        bool UsesExternalCanonicalTitle, BoundaryProof Proof = default);

    internal sealed record AIrhythmCanonicalRecordingWorkAggregate(
        string GenreKey,
        string WorkKey,
        string DisplayTitle,
        int RecordingCount,
        int DistinctServiceCount,
        IReadOnlyDictionary<AIrhythmServiceIdentity, int> ServiceRecordingCounts);

    internal sealed record AIrhythmCanonicalRecordingGenreAggregate(
        string GenreKey,
        int RecordingCount,
        IReadOnlyList<AIrhythmCanonicalRecordingWorkAggregate> Works);

    internal sealed record AIrhythmCanonicalRecordingTotalAggregate(
        string WorkKey,
        string DisplayTitle,
        int RecordingCount);

    private static string CanonicalTimeBand(int hour)
        => hour switch
        {
            >= 5 and < 10 => "朝",
            >= 10 and < 17 => "昼",
            >= 17 and < 20 => "夕方",
            >= 20 => "夜",
            _ => "深夜"
        };

    private static AIrhythmCanonicalEvidenceFacts CanonicalEvidenceFacts(
        string? title,
        string? genre,
        AIrhythmServiceIdentity service,
        DateTimeOffset start,
        AIrhythmEvidenceIdentityContext context)
    {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalDetailStart = GC.GetAllocatedBytesForCurrentThread();
#endif
        var rawTitle = (title ?? string.Empty).Trim();
        var externalTitle = PreEvaluationTitle(rawTitle, context);
        var usesExternalCanonicalTitle = !string.Equals(externalTitle, rawTitle, StringComparison.Ordinal);
        var analysisTitle = InterpretedAiredTitle(externalTitle, context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterPreEvaluation = GC.GetAllocatedBytesForCurrentThread();
        context.CanonicalPreEvaluationTitleBytes += canonicalAfterPreEvaluation - canonicalDetailStart;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var workKeyMissesBefore = context.LocalWorkKeyCacheMisses;
#endif
        var localWorkKey = LocalWorkKeyCached(analysisTitle, service, context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterLocalWorkKey = GC.GetAllocatedBytesForCurrentThread();
        var localWorkAllocation = canonicalAfterLocalWorkKey - canonicalAfterPreEvaluation;
        context.CanonicalLocalWorkKeyBytes += localWorkAllocation;
        if (context.LocalWorkKeyCacheMisses != workKeyMissesBefore)
        {
            context.CanonicalLocalWorkKeyMissCalls++;
            context.CanonicalLocalWorkKeyMissBytes += localWorkAllocation;
        }
        else
        {
            context.CanonicalLocalWorkKeyHitCalls++;
            context.CanonicalLocalWorkKeyHitBytes += localWorkAllocation;
        }
#endif
        var canonicalWorkKey = CanonicalWorkIdentity(analysisTitle, service, context, localWorkKey, start);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterAliasResolution = GC.GetAllocatedBytesForCurrentThread();
        context.CanonicalAliasResolutionBytes += canonicalAfterAliasResolution - canonicalAfterLocalWorkKey;
#endif
        var genreKey = RawGenre(genre);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterGenre = GC.GetAllocatedBytesForCurrentThread();
        context.CanonicalGenreBytes += canonicalAfterGenre - canonicalAfterAliasResolution;
#endif
        var terms = TitleTokensCached(AiredTitleEvidenceText(analysisTitle), context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterTokens = GC.GetAllocatedBytesForCurrentThread();
        context.CanonicalTokensBytes += canonicalAfterTokens - canonicalAfterGenre;
#endif
        var isReplay = IsReplayTitle(title);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var canonicalAfterReplay = GC.GetAllocatedBytesForCurrentThread();
        context.CanonicalReplayBytes += canonicalAfterReplay - canonicalAfterTokens;
#endif
        var resultFacts = new AIrhythmCanonicalEvidenceFacts(
            canonicalWorkKey,
            genreKey,
            service,
            start.Hour,
            CanonicalTimeBand(start.Hour),
            terms,
            isReplay,
            usesExternalCanonicalTitle, SharedProof(analysisTitle, localWorkKey, canonicalWorkKey, context));
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        if (context.WorkAliases is WorkAliasTable auditTable
            && auditTable.Boundaries.Matched.TryGetValue(analysisTitle, out var trace))
        {
            var audit = auditTable.Boundaries;
            audit.Facts[resultFacts] = (trace.Literal, trace.Root, localWorkKey,
                audit.Decisions.Contains((analysisTitle, start.Year)),
                audit.ProofUses.Contains((analysisTitle, canonicalWorkKey)));
        }
#endif
        return resultFacts;
    }

    private static AIrhythmCanonicalEvidenceFacts CanonicalEvidenceFacts(TvAirProgramEventDto item, AIrhythmEvidenceIdentityContext context)
    {
        if (context.ProgramFacts.TryGetValue(item, out var cached))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.CanonicalFactsHits++;
#endif
            return cached;
        }
        var facts = CanonicalEvidenceFacts(item.Title, item.Genre, ServiceIdentityOf(item), item.Start, context);
        context.ProgramFacts[item] = facts;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.CanonicalFactsMisses++;
#endif
        return facts;
    }

    private static AIrhythmCanonicalEvidenceFacts CanonicalEvidenceFacts(TvAirReservationDto item, AIrhythmEvidenceIdentityContext context)
    {
        if (context.ReservationFacts.TryGetValue(item, out var cached))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.CanonicalFactsHits++;
#endif
            return cached;
        }
        var facts = CanonicalEvidenceFacts(item.ProgramTitle, string.Empty, ServiceIdentityOf(item), item.Start, context);
        context.ReservationFacts[item] = facts;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.CanonicalFactsMisses++;
#endif
        return facts;
    }

    private static AIrhythmCanonicalEvidenceFacts CanonicalEvidenceFacts(TvAirRecordingHistoryDto item, AIrhythmEvidenceIdentityContext context)
    {
        if (context.HistoryFacts.TryGetValue(item, out var cached))
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            context.CanonicalFactsHits++;
#endif
            return cached;
        }
        var start = item.ActualStart ?? item.Start;
        var facts = CanonicalEvidenceFacts(item.ProgramTitle, item.Genre, ServiceIdentityOf(item), start, context);
        context.HistoryFacts[item] = facts;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        context.CanonicalFactsMisses++;
#endif
        return facts;
    }

    // Only comparison keys are normalized. All output characters come from
    // original text elements, including full-width punctuation and spaces.
    private sealed record RawLabel(string Key, string[] Letters, string[] Gaps);

    private static readonly AIrhythmTitleTransformCache<(string Raw, string Work, string Hint), RawLabel> RawLabels = new();

    private static RawLabel ReadRawLabel(string raw, string work, string hint)
        => RawLabels.GetOrAdd((raw, work, hint), raw.Length + work.Length + hint.Length,
            static x => AlignRawLabel(x.Raw, x.Work, x.Hint));

    private static RawLabel AlignRawLabel(string raw, string work, string hint)
    {
        // Removed broadcast tags are structural boundaries. A symbol
        // following a tag cannot move backwards into the work title.
        HashSet<int>? tagOffsets = null;
        var removed = 0;
        var source = Regex.Replace(raw, PremierePattern + @"|[\[［][^\]］]{1,10}[\]］]", m =>
        {
            if (!string.IsNullOrWhiteSpace(StripNonIdentityBroadcastAnnotations(
                m.Value.Normalize(NormalizationForm.FormKC)))) return m.Value;
            (tagOffsets ??= new()).Add(m.Index - removed);
            removed += m.Length;
            return "";
        });
        var starts = StringInfo.ParseCombiningCharacters(source);
        var index = new List<(int Start, int End)>();
        var compact = new StringBuilder();
        for (int i = 0; i < starts.Length; i++)
        {
            int end = i + 1 < starts.Length ? starts[i + 1] : source.Length;
            var element = source[starts[i]..end];
            var folded = CompactIdentity(element.Normalize(NormalizationForm.FormKC));
            compact.Append(folded);
            for (int j = 0; j < folded.Length; j++) index.Add((starts[i], end));
        }
        var text = compact.ToString();
        var key = CompactIdentity(work.Normalize(NormalizationForm.FormKC));
        var at = text.IndexOf(key, StringComparison.Ordinal);
        if (at < 0 || key.Length == 0)
        {
            key = CompactIdentity(hint.Normalize(NormalizationForm.FormKC));
            at = text.IndexOf(key, StringComparison.Ordinal);
        }
        if (at < 0 || key.Length == 0)
        {
            var local = CompactIdentity(EvidenceSeriesKey(raw).Normalize(NormalizationForm.FormKC));
            at = text.IndexOf(local, StringComparison.Ordinal);
            key = local;
        }
        if (at < 0 || key.Length == 0) { at = 0; key = text; }
        if (key.Length == 0) return new("", new[] { raw }, new[] { "", "" });
        var letters = new string[key.Length];
        var gaps = new string[key.Length + 1];
        int first = index[at].Start;
        int previous = first;
        var prefix = source[..first].TrimStart();
        gaps[0] = prefix.Length > 0 && hint.StartsWith(prefix.Normalize(NormalizationForm.FormKC),
            StringComparison.Ordinal) ? prefix : "";
        for (int i = 0; i < key.Length; i++)
        {
            var (begin, end) = index[at + i];
            if (i > 0) gaps[i] = begin > previous ? source[previous..begin] : "";
            letters[i] = end > previous ? source[begin..end] : "";
            previous = end;
        }
        // Read complete raw text elements. Only structural boundaries
        // terminate the run. Its actual length is decided across originals.
        var stop = previous;
        int nesting = 0;
        for (int i = first - gaps[0].Length; i < previous; i++)
        {
            if (char.GetUnicodeCategory(source[i]) == UnicodeCategory.OpenPunctuation) nesting++;
            else if (char.GetUnicodeCategory(source[i]) == UnicodeCategory.ClosePunctuation && nesting > 0) nesting--;
        }
        while (stop < source.Length && tagOffsets?.Contains(stop) != true)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(source, stop);
            if (char.IsLetterOrDigit(source, stop) || char.IsWhiteSpace(source, stop)
                || category == UnicodeCategory.OpenPunctuation || IsHeadlineDivider(source, stop)) break;
            if (category == UnicodeCategory.ClosePunctuation)
            {
                if (nesting == 0) break;
                nesting--;
            }
            var next = stop + StringInfo.GetNextTextElementLength(source.AsSpan(stop));
            if (next < source.Length && (char.IsDigit(source[next]) || char.IsWhiteSpace(source[next]))
                && Regex.IsMatch(source[stop..].Normalize(NormalizationForm.FormKC),
                    "^(?:" + AIrhythmDataState.RecoveryEpisodeMarkerPattern + ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                break;
            stop = next;
        }
        gaps[^1] = source[previous..stop];
        return new(key, letters, gaps);
    }

    private static string RawWorkLabel(string work, IEnumerable<(string Raw, string Hint)> originals)
    {
        var samples = originals.Distinct().Select(x => ReadRawLabel(x.Raw, work, x.Hint)).ToArray();
        if (samples.Length == 0) return string.Empty;
        var target = CompactIdentity(work.Normalize(NormalizationForm.FormKC));
        var full = samples.GroupBy(x => x.Key, StringComparer.Ordinal)
            .OrderByDescending(g => g.Key == target).ThenByDescending(g => g.Key.Length)
            .ThenByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        var example = full.GroupBy(x => string.Concat(x.Letters), StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().First();
        var shared = (string[])example.Gaps.Clone();
        foreach (var sample in samples)
        {
            // Align omissions from both ends. A missing position cannot
            // corroborate a symbol, but the observed terminal still counts.
            int left = 0, right = 0;
            int limit = Math.Min(example.Key.Length, sample.Key.Length);
            while (left < limit && example.Key[left] == sample.Key[left]) left++;
            while (right < limit && example.Key[^(right + 1)] == sample.Key[^(right + 1)]) right++;
            for (int i = 0; i < shared.Length; i++)
            {
                if (shared[i].Length == 0) continue;
                var slot = i == 0 ? 0 : i == shared.Length - 1 ? sample.Gaps.Length - 1
                    : i < left ? i : i > example.Key.Length - right ? sample.Key.Length - (example.Key.Length - i) : -1;
                if (slot < 0) { shared[i] = ""; continue; }
                var other = sample.Gaps[slot];
                if (string.Equals(shared[i], other, StringComparison.Ordinal)) continue;
                int keep = 0;
                while (keep < shared[i].Length && keep < other.Length)
                {
                    var size = StringInfo.GetNextTextElementLength(shared[i].AsSpan(keep));
                    if (size != StringInfo.GetNextTextElementLength(other.AsSpan(keep))
                        || !shared[i].AsSpan(keep, size).SequenceEqual(other.AsSpan(keep, size))) break;
                    keep += size;
                }
                shared[i] = shared[i][..keep];
            }
        }
        var result = new StringBuilder(shared[0]);
        for (int i = 0; i < example.Letters.Length; i++) result.Append(example.Letters[i]).Append(shared[i + 1]);
        return result.ToString();
    }

    internal static string CanonicalWorkDisplayTitle(
        TvAirRecordingHistoryDto item, AIrhythmEvidenceIdentityContext context)
    {
        var work = CanonicalWorkKey(item, context);
        var form = HistoricalGenreFormCached(item.ProgramTitle, item.Genre, context);
        if (context.RecordingLabels.TryGetValue((work, form), out var label)) return label;
        return RawWorkLabel(work, new[] { RecordingLabelSource(item, work, context) });
    }

    private static (string Raw, string Hint) RecordingLabelSource(TvAirRecordingHistoryDto item,
        string work, AIrhythmEvidenceIdentityContext context)
    {
        var raw = item.ProgramTitle ?? string.Empty;
        if (context.QuoteRoles.Head(raw) is { } body && EvidenceSeriesKey(body) == work)
            return (body, body);
        return (raw, DisplayBoundaryHint(item, context));
    }

    private static string DisplayBoundaryHint(
        TvAirRecordingHistoryDto item,
        AIrhythmEvidenceIdentityContext context)
    {
        if (IdentifyEdition(item.ProgramTitle) is { } edition) return edition.Display;
        var service = ServiceIdentityOf(item);
        var externalTitle = PreEvaluationTitle(item.ProgramTitle, context);
        var analysisTitle = InterpretedAiredTitle(externalTitle, context);
        var localWorkKey = LocalWorkKeyCached(analysisTitle, service, context);
        var aired = item.ActualStart ?? item.Start;
        var canonicalWorkKey = CanonicalWorkIdentity(analysisTitle, service, context, localWorkKey, aired);

        // Presentation follows the already settled Work, including its annual identity.
        if (TryCanonicalTournamentWork(analysisTitle, aired, out var annualWork, out var tournamentDisplay)
            && string.Equals(annualWork, canonicalWorkKey, StringComparison.OrdinalIgnoreCase))
            return tournamentDisplay;

        // Project the same Work role used for grouping. Do not revive a suffix
        // that the corpus-supported title boundary excluded from its identity.
        var displayTitle = SeriesDisplayTitle(
            string.Equals(analysisTitle, externalTitle, StringComparison.Ordinal)
                ? item.ProgramTitle : analysisTitle);
        if (IsCorroboratedParenthesizedWorkSequence(item.ProgramTitle, service, context.NumericLocalValuesByService)
            && TryParseTrailingParenthesizedNumber(item.ProgramTitle, out var stem, out _))
        {
            var sequenceLabel = SeriesDisplayTitle(stem);
            if (sequenceLabel.Length > 0)
                displayTitle = sequenceLabel;
        }

        // 録画実績・復旧 — The canonical Work may have separated a leading 【...】 broadcast container.  Dashboard labels
        // must project that same decision instead of re-attaching the container from the raw history title.
        // Accept the remainder only when it reproduces the already-decided canonical Work key exactly; this is
        // presentation projection, not a second identity rule.
        if (canonicalWorkKey.Length >= 3)
        {
            var containerParts = ParseLeadingContainerParts(displayTitle);
            if (!string.IsNullOrWhiteSpace(containerParts.Container))
            {
                var remainderDisplay = SeriesDisplayTitle(containerParts.Remainder);
                if (remainderDisplay.Length > 0
                    && string.Equals(CompactIdentity(remainderDisplay), canonicalWorkKey, StringComparison.OrdinalIgnoreCase))
                    return remainderDisplay;
            }
        }

        // 作品識別 — WorkAliases are part of the common canonical Work Identity.  Dashboard labels must not
        // re-expand an alias-resolved Work back to one evidence row's longer variant.  When the canonical key is
        // an evidence-backed prefix of the human-readable title, project that exact prefix as the display label.
        // This changes presentation only; Work grouping, Score, Continuity and all other canonical facts remain
        // owned by CanonicalWorkKey.
        if (canonicalWorkKey.Length >= 3
            && canonicalWorkKey.Length < localWorkKey.Length
            && TryProjectCanonicalWorkDisplayPrefix(displayTitle, canonicalWorkKey, out var canonicalDisplay))
            return canonicalDisplay;

        if (IsInteriorAbbreviation(localWorkKey, canonicalWorkKey)
            && context.WorkAliases.TryGetValue(new(localWorkKey), out var expanded)
            && expanded == canonicalWorkKey)
            return expanded;
        if (context.WorkAliases is WorkAliasTable aliases
            && aliases.Supported.Contains(new(localWorkKey)) && canonicalWorkKey.Length > 0)
        {
            var text = displayTitle.Normalize(NormalizationForm.FormKC);
            var positions = Enumerable.Range(0, text.Length).Where(i => char.IsLetterOrDigit(text[i])).ToArray();
            var start = CompactIdentity(text).IndexOf(canonicalWorkKey, StringComparison.Ordinal);
            if (start >= 0 && start + canonicalWorkKey.Length <= positions.Length)
                return text[positions[start]..(positions[start + canonicalWorkKey.Length - 1] + 1)];
        }
        return displayTitle;
    }

    private static bool TryProjectCanonicalWorkDisplayPrefix(
        string displayTitle,
        string canonicalWorkKey,
        out string projected)
    {
        projected = string.Empty;
        if (string.IsNullOrWhiteSpace(displayTitle) || canonicalWorkKey.Length < 3)
            return false;

        var compactIndex = 0;
        for (var i = 0; i < displayTitle.Length; i++)
        {
            var ch = displayTitle[i];
            if (!char.IsLetterOrDigit(ch))
                continue;

            if (compactIndex >= canonicalWorkKey.Length
                || char.ToLowerInvariant(ch) != char.ToLowerInvariant(canonicalWorkKey[compactIndex]))
                return false;

            compactIndex++;
            if (compactIndex != canonicalWorkKey.Length)
                continue;

            var boundary = i + 1;
            if (boundary + 1 < displayTitle.Length
                && (displayTitle[boundary] is '!' or '！' or '?' or '？')
                && char.IsWhiteSpace(displayTitle[boundary + 1]))
                boundary++;
            var candidate = displayTitle[..boundary]
                .Trim()
                .TrimEnd('～', '~', '・', '：', ':', '-', '－');
            if (candidate.Length == 0
                || !string.Equals(CompactIdentity(candidate), canonicalWorkKey, StringComparison.OrdinalIgnoreCase))
                return false;

            projected = candidate;
            return true;
        }

        return false;
    }

    // A single recording-fact projection supplies both overall and genre rankings. Per-airing
    // EPG genres may differ for the same programme, but a Work must have one category within
    // the dashboard. Preserve the raw genre in every fact for factual provenance.
    private sealed record CanonicalRecordingDashboardRow(
        string WorkKey, string DisplayTitle, string GenreKey, AIrhythmServiceIdentity ServiceIdentity,
        string BroadcastForm);

    private sealed class CanonicalDashboardWorkGroupComparer : IEqualityComparer<(string WorkKey, string BroadcastForm)>
    {
        public bool Equals((string WorkKey, string BroadcastForm) left, (string WorkKey, string BroadcastForm) right)
            => StringComparer.OrdinalIgnoreCase.Equals(left.WorkKey, right.WorkKey)
                && StringComparer.Ordinal.Equals(left.BroadcastForm, right.BroadcastForm);

        public int GetHashCode((string WorkKey, string BroadcastForm) key)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.WorkKey),
                StringComparer.Ordinal.GetHashCode(key.BroadcastForm));
    }
    private static readonly CanonicalDashboardWorkGroupComparer DashboardWorkGroupComparer = new();

    private static CanonicalRecordingDashboardRow[] BuildCanonicalRecordingDashboardRows(
        AIrhythmRuntimeSnapshot snapshot,
        AIrhythmEvidenceIdentityContext context)
    {
        if (!ReferenceEquals(context.LabelHistory, snapshot.History))
        {
            var labels = new Dictionary<(string WorkKey, string BroadcastForm), string>(DashboardWorkGroupComparer);
            foreach (var group in snapshot.History.GroupBy(item => (
                WorkKey: CanonicalWorkKey(item, context),
                BroadcastForm: HistoricalGenreFormCached(item.ProgramTitle, item.Genre, context)), DashboardWorkGroupComparer))
            {
                labels[group.Key] = RawWorkLabel(group.Key.WorkKey, group.Select(item =>
                    RecordingLabelSource(item, group.Key.WorkKey, context)));
            }
            context.RecordingLabels = labels;
            context.LabelHistory = snapshot.History;
        }
        return snapshot.History
            .Select(item =>
            {
                var facts = CanonicalEvidenceFacts(item, context);
                return new CanonicalRecordingDashboardRow(
                    facts.WorkKey, CanonicalWorkDisplayTitle(item, context), facts.GenreKey, facts.ServiceIdentity,
                    HistoricalGenreFormCached(item.ProgramTitle, item.Genre, context));
            })
            .Where(x => x.WorkKey.Length > 0 && x.DisplayTitle.Length > 0)
            .ToArray();

    }

    private static string CanonicalRecordingDashboardLabel(
        IEnumerable<CanonicalRecordingDashboardRow> workRows)
    {
        var label = workRows.First().DisplayTitle;
        return label;
    }

    internal static IReadOnlyList<AIrhythmCanonicalRecordingGenreAggregate> BuildCanonicalRecordingAggregates(
        AIrhythmRuntimeSnapshot snapshot,
        AIrhythmEvidenceIdentityContext context)
    {
        // Film, promotion and factual broadcasts are separate from narrative
        // airings even if a shared normalized Work name was emitted upstream.
        // Each per-airing genre comes from CanonicalEvidenceFacts, never votes.
        var works = BuildCanonicalRecordingDashboardRows(snapshot, context)
            .GroupBy(x => x.GenreKey, StringComparer.Ordinal)
            .SelectMany(bucket => bucket.GroupBy(x => (x.WorkKey, x.BroadcastForm), DashboardWorkGroupComparer)
            .Select(workGroup =>
            {
                var genreKey = bucket.Key;
                var serviceCounts = workGroup
                    .Where(x => x.ServiceIdentity.IsValid)
                    .GroupBy(x => x.ServiceIdentity)
                    .ToDictionary(x => x.Key, x => x.Count());
                return new AIrhythmCanonicalRecordingWorkAggregate(
                    genreKey, workGroup.Key.WorkKey, CanonicalRecordingDashboardLabel(workGroup),
                    workGroup.Count(), serviceCounts.Count, serviceCounts);
            }))
            .ToArray();

        return works
            .GroupBy(x => x.GenreKey, StringComparer.Ordinal)
            .Select(genreGroup =>
            {
                var groupedWorks = genreGroup
                    .OrderByDescending(x => x.RecordingCount)
                    .ThenBy(x => x.DisplayTitle, StringComparer.Ordinal)
                    .ToArray();
                return new AIrhythmCanonicalRecordingGenreAggregate(
                    genreGroup.Key, groupedWorks.Sum(x => x.RecordingCount), groupedWorks);
            })
            .OrderByDescending(x => x.RecordingCount)
            .ThenBy(x => x.GenreKey, StringComparer.Ordinal)
            .ToArray();
    }

    internal static IReadOnlyList<AIrhythmCanonicalRecordingTotalAggregate> BuildCanonicalRecordingWorkTotals(
        AIrhythmRuntimeSnapshot snapshot,
        AIrhythmEvidenceIdentityContext context)
        => BuildCanonicalRecordingDashboardRows(snapshot, context)
            .GroupBy(x => (x.WorkKey, x.BroadcastForm), DashboardWorkGroupComparer)
            .Select(workGroup => new AIrhythmCanonicalRecordingTotalAggregate(
                workGroup.Key.WorkKey, CanonicalRecordingDashboardLabel(workGroup), workGroup.Count()))
            .OrderByDescending(x => x.RecordingCount)
            .ThenBy(x => x.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string BuildEvidenceIdentityFingerprint(AIrhythmEvidenceIdentityContext context)
    {
        var numeric = string.Join(";", context.NumericLocalValuesByService
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{x.Key}:{string.Join(',', x.Value)}"));
        var aliases = string.Join(";", context.WorkAliases
            .OrderBy(x => x.Key.WorkKey, StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{x.Key.WorkKey}->{x.Value}"));
        var externalTitles = string.Join(";", context.ExternalCanonicalTitles
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{x.Key}->{x.Value}"));
        var promotions = string.Join(";", context.NormalizationPromotions
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => $"{x.Key}->{x.Value.LearnedWork}|{x.Value.IndependentFamilyEvidence}"));
        var boundaries = context.WorkAliases is WorkAliasTable table
            ? table.Boundaries.Fingerprint() + "#" + string.Join(";", table.Supported.Select(k => "+" + k).Concat(table.Disputed.Select(k => "-" + k))
                .Concat(table.Roots.Select(k => "=" + k))
                .OrderBy(k => k, StringComparer.Ordinal)) : "";
        return $"{numeric}#{aliases}#{externalTitles}#{promotions}#{boundaries}#{context.QuotedDescriptionRoles}#{context.QuoteRoles.Signature}";
    }

    internal readonly record struct AIrhythmLocalEpisodeIdentity(
        string WorkKey,
        int EpisodeNumber,
        bool IsReplay,
        AIrhythmServiceIdentity ServiceIdentity);

    private readonly record struct AIrhythmLocalContinuitySource(
        AIrhythmLocalEpisodeIdentity Identity,
        string SourceKind,
        DateTimeOffset SourceTime);

    private readonly record struct AIrhythmLocalContinuityEvaluation(
        string WorkKey,
        int EpisodeNumber,
        AIrhythmLocalEvidenceStrength Strength,
        bool DifferentService,
        int EpisodeDistance,
        bool Replay,
        string SourceKind);

    private readonly record struct AIrhythmLocalEvidenceShadowRow(
        string CandidateKey,
        string Work,
        int Episode,
        AIrhythmLocalEvidenceStrength Continuity,
        int RecordingCount,
        int ReservationCount,
        int ActiveDays,
        int ActiveWeeks,
        int LastSeenDays,
        AIrhythmLocalEvidenceStrength Interest,
        AIrhythmLocalEvidenceFamily DominantFamily,
        string ProposedAdjustment,
        bool DifferentService,
        int EpisodeDistance,
        bool Replay,
        string ContinuitySourceKind);

    private static readonly Regex ReplayMarker447 = new(@"(?:\[\s*再\s*\]|【\s*再\s*】)", RegexOptions.CultureInvariant);
    private static readonly AIrhythmTitleTransformCache<string, bool> ReplayTitles = new();

    private static bool IsReplayTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return ReplayTitles.GetOrAdd(title, title.Length, static raw => ComputeReplayTitle(raw));
    }

    private static bool ComputeReplayTitle(string title)
    {
        var normalized = title.Normalize(NormalizationForm.FormKC);
        return ReplayMarker447.IsMatch(normalized)
            || normalized.Contains("再放送", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("アンコール", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("リピート", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct AIrhythmExplicitEpisodeAnalysis(
        bool HasSingleEpisode,
        int EpisodeNumber,
        bool HasTrailingParenthesizedNumber,
        string ParenthesizedStem,
        int ParenthesizedValue);


    private static bool HasExplicitEpisodeMarkerSignal(string title)
    {
        // 作品識別 — Retain this prefilter exactly aligned with AnalyzeExplicitEpisode's accepted syntax. A generic
        // 'e'/'E' is not sufficient: the canonical regex only accepts episode/ep, while '#'/＃/♯ and 話 cover the
        // other deterministic episode forms. Avoiding false positives here prevents ordinary Latin-script titles
        // from paying FormKC + regex costs.
        if (title.IndexOf('#') >= 0 || title.IndexOf('＃') >= 0 || title.IndexOf('♯') >= 0 || title.IndexOf('話') >= 0)
            return true;

        for (var i = 0; i + 1 < title.Length; i++)
        {
            var first = title[i];
            if (first is not ('e' or 'E' or 'ｅ' or 'Ｅ'))
                continue;

            var second = title[i + 1];
            if (second is 'p' or 'P' or 'ｐ' or 'Ｐ')
                return true;
        }

        return false;
    }

    private static AIrhythmExplicitEpisodeAnalysis AnalyzeExplicitEpisode(
        string? title,
        bool includeTrailingParenthesizedStructure = false)
    {
        if (string.IsNullOrWhiteSpace(title))
            return default;

        if (title.Contains('.') || title.Contains('．'))
            title = AIrhythmDataState.RecoveryText(title);
        var hasMarkerSignal = HasExplicitEpisodeMarkerSignal(title) || title.Contains('章');
        var mayHaveTrailingParenthesizedNumber = includeTrailingParenthesizedStructure
            && (title.IndexOf('(') >= 0 || title.IndexOf('（') >= 0);
        if (!hasMarkerSignal && !mayHaveTrailingParenthesizedNumber)
            return default;

        // 作品識別 — Episode structure has one canonical parser. Normalize and strip broadcast-only annotations
        // once, then derive explicit episode and trailing-parenthesized structure from the same text. Evidence
        // corroboration remains a separate decision over this parsed structure; it must not reparse the title.
        var normalized = StripNonIdentityBroadcastAnnotations(title.Normalize(NormalizationForm.FormKC));
        // 作品識別 — Episode numbers in a later announcement belong to a different Work. Apply the same
        // on-air/title-detail boundary as the canonical Work parser.
        if (TrySplitAiredTitleAndDetail(normalized, out var airedTitle, out _))
            normalized = airedTitle;

        var parenthesizedStem = string.Empty;
        var parenthesizedValue = 0;
        var hasTrailingParenthesizedNumber = false;
        if (mayHaveTrailingParenthesizedNumber)
        {
            var parenthesizedMatch = FixedRegex.Match(normalized.Trim(), @"^(.*?)[（(]\s*([0-9]+)\s*[）)]\s*$");
            if (parenthesizedMatch.Success
                && int.TryParse(parenthesizedMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parenthesizedValue))
            {
                parenthesizedStem = FixedRegex.Replace(parenthesizedMatch.Groups[1].Value, @"\s+", " ").Trim();
                hasTrailingParenthesizedNumber = parenthesizedStem.Length >= 2;
            }
        }

        if (!hasMarkerSignal)
            return new AIrhythmExplicitEpisodeAnalysis(false, 0, hasTrailingParenthesizedNumber, parenthesizedStem, parenthesizedValue);

        // One syntax and one ambiguity gate for continuity, archive indexing and recovery.
        var match = Regex.Match(normalized, AIrhythmDataState.RecoveryEpisodeMarkerPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var single = AIrhythmDataState.TrySingleEpisodeMarker(normalized, match, out var number);
        return new AIrhythmExplicitEpisodeAnalysis(single, single ? number : 0,
            hasTrailingParenthesizedNumber, parenthesizedStem, parenthesizedValue);
    }

    // 録画実績・復旧 — A recovery identity describes one repeatable broadcast, not a recommendation Work.
    // Episodes retain their explicit episode/season identity; films retain their whole-title identity.
    // Unnumbered standalone works require a strict complete title, broadcast length.
    // These independent axes are shared by failed recordings, future EPG candidates and verified replacements.
    // The EPG title alone cannot establish that two regularly changing programmes have the same content.
    internal readonly record struct AIrhythmRecoveryBroadcastIdentity(
        string Work, string Form, int EpisodeNumber, string CompleteTitle, int SeasonNumber,
        int DurationSeconds = 0)
    {
        // Only in the transient offer plan. Clean history retains its original identity.
        internal string? OfferDescription { get; init; }
    }

    // Keep the measured length. Rounding before matching splits adjacent editions.
    private static int RecoveryDurationSeconds(int durationSeconds) => Math.Max(0, durationSeconds);

    private static bool TryRecoverySeasonNumber(string title, out int seasonNumber)
    {
        seasonNumber = 0;
        // Accept only explicit ordinal season wording; plain year/episode/Part numbers never
        // establish a season. Inspect the entire on-air title, including text after #N,
        // because broadcasters often put "第2期" in their episode description.
        var normalized = StripNonIdentityBroadcastAnnotations(title.Normalize(NormalizationForm.FormKC));
        var matches = FixedRegex.Matches(normalized,
            @"(?<![A-Za-z0-9])(?:第\s*(?<ordinal>[1-9][0-9]?)\s*(?:期|シーズン|シリーズ)|(?<ordinal>[1-9][0-9]?)\s*(?:期|シーズン)|(?:シーズン|season)\s*[:：-]?\s*(?<ordinal>[1-9][0-9]?)(?![A-Za-z0-9]))",
            RegexOptions.IgnoreCase);
        foreach (Match match in matches)
        {
            var numberText = match.Groups["ordinal"].Value;
            if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number == 0)
                return false;
            // Contradictory explicit season markers make a broadcast uncertain, not season 0.
            if (seasonNumber != 0 && seasonNumber != number) return false;
            seasonNumber = number;
        }
        return true;
    }

    private static readonly AIrhythmTitleTransformCache<(string Title, string Culture), bool> RecoverySyntaxCache = new();

    private static bool HasRecoverySyntax(string title)
        => RecoverySyntaxCache.GetOrAdd((title, CultureInfo.CurrentCulture.Name), title.Length,
            static input => ContainsRecoverySyntax(input.Title));

    private static bool ContainsRecoverySyntax(string title)
    {
        // Every accepted episode form needs a digit after width folding.
        // Skip all three regex paths for titles with no episode number.
        title = AIrhythmDataState.RecoveryText(title);
        if (!title.AsSpan().ContainsAnyInRange('0', '9')) return false;
        return AIrhythmDataState.HasContractedRecoveryEpisodeGroup(title)
            || AIrhythmDataState.HasRecoveryEpisodeSyntax(title)
            || AIrhythmDataState.TryRecoveryMultiEpisodeRange(title, out _, out _, out _);
    }

    private static readonly AIrhythmTitleTransformCache<string, string> FilmTitles = new();
    // Preserve language editions before removing generic broadcast flags.
    private static string RecoveryEditionText(string value)
        => FixedRegex.Replace(AIrhythmDataState.RecoveryText(value),
            @"\[\s*(吹|字幕|二)\s*\]", "【$1】");

    private static string RecoveryFilmTitle(string title)
        => FilmTitles.GetOrAdd(title, title.Length, static value =>
        {
            var normalized = StripNonIdentityBroadcastAnnotations(RecoveryEditionText(value)).Trim();
            normalized = FixedRegex.Replace(normalized, @"^映画(?=\s|[:：]|[「『])\s*[:：]?\s*", string.Empty);
            return CompactIdentity(normalized);
        });

    internal static bool TryCanonicalRecoveryBroadcastIdentity(
        string? title, string? rawGenre, AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context, out AIrhythmRecoveryBroadcastIdentity identity,
        int broadcastDurationSeconds = 0)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(title)) return false;
        title = NormalizeBroadcastEnvelope(title);
        var form = TitleEvidence(title, context).Form;
        if (form == "promotion") return false;
        var isFilm = form == "film" || IsFilmGenre(rawGenre);

        // One shared gate prevents multi-episode listings from turning into a film or standalone
        // replay by falling through when an exact single episode cannot be established.
        var hasEpisodeSyntax = HasRecoverySyntax(title);
        if (isFilm)
        {
            if (hasEpisodeSyntax) return false;
            var completeTitle = RecoveryFilmTitle(title);
            if (completeTitle.Length == 0) return false;
            identity = new AIrhythmRecoveryBroadcastIdentity(string.Empty, "film", 0, completeTitle, 0);
            return true;
        }

        if (hasEpisodeSyntax)
        {
            // Recovery is a persistent content guarantee. Do not let a changing preference alias
            // retroactively merge distinct episodes or reopen a previously verified recording.
            if (!AIrhythmDataState.TryRecoveryEpisodeKey(title, out var episodeKey))
                return false;
            var hash = episodeKey.LastIndexOf('#');
            if (hash < 0 || !int.TryParse(episodeKey.AsSpan(hash + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number)
                || !TryRecoverySeasonNumber(title, out var seasonNumber))
                return false;
            // A shortened preference key (sometimes just a season) cannot identify a work.
            // Keep the exact aired edition instead of discarding the episode or pooling seasons.
            if (!TryBuildLocalEpisodeIdentity(title, service, null, null, out var episodeIdentity)
                || (episodeIdentity.WorkKey.Length < 4 && episodeIdentity.WorkKey != episodeKey[..hash])
                || FixedRegex.IsMatch(episodeIdentity.WorkKey, @"^(?:第?\d+(?:期|シーズン|シリーズ)|(?:season|シーズン)\d+)$", RegexOptions.IgnoreCase))
            {
                if (MayContainTournamentScheduleSuffix(title) && HasTournamentWorkBoundary(title)
                    && HasParsedTournamentBroadcastSchedule(ParseCanonicalTitleParts(title)))
                    return false;
                var exact = StandaloneTitleKey(title);
                identity = new AIrhythmRecoveryBroadcastIdentity(exact, "exact_episode",
                    number, exact, seasonNumber);
                return true;
            }
            if (number != episodeIdentity.EpisodeNumber) return false;
            var roles = ParseCanonicalTitleParts(title);
            if (roles.Event.Length != 0 || roles.Stage.Length != 0 || roles.Part.Length != 0)
            {
                var exact = StandaloneTitleKey(title);
                identity = new AIrhythmRecoveryBroadcastIdentity(exact, "exact_episode",
                    number, exact, seasonNumber);
                return true;
            }
            identity = new AIrhythmRecoveryBroadcastIdentity(episodeIdentity.WorkKey, "series", number,
                string.Empty, seasonNumber);
            return true;
        }

        return TryBoundRecoveryIdentity(title, service, broadcastDurationSeconds, out identity);
    }

    private static bool TryBoundRecoveryIdentity(string title, AIrhythmServiceIdentity service,
        int broadcastDurationSeconds, out AIrhythmRecoveryBroadcastIdentity identity)
    {
        identity = default;
        // Content length is independent of the transport.
        // A missing duration, contradictory season or conflicting observations must remain deferred.
        var bucket = RecoveryDurationSeconds(broadcastDurationSeconds);
        if (bucket == 0
            || !TryRecoverySeasonNumber(title, out var season))
            return false;
        var fullKey = StandaloneTitleKey(title);
        if (CompactIdentity(fullKey).Length == 0) return false;
        identity = new AIrhythmRecoveryBroadcastIdentity(string.Empty, "standalone", 0, fullKey, season,
            bucket);
        return true;
    }

    private static readonly AIrhythmTitleTransformCache<string, string> StandaloneTitles = new();
    private static string StandaloneTitleKey(string title)
        => StandaloneTitles.GetOrAdd(title, title.Length, static value =>
            FixedRegex.Replace(StripNonIdentityBroadcastAnnotations(Regex.Replace(RecoveryEditionText(value),
                @"\[\s*([前後])\s*\]", "【$1】")).Trim(),
            @"\s+", " ").ToLowerInvariant());

    internal sealed class RecoveryResolutionIndex
    {
        private readonly AIrhythmEvidenceIdentityContext _context;
        private sealed record CleanIndex(HashSet<AIrhythmRecoveryBroadcastIdentity> Exact,
            Dictionary<(string Title, int Season), List<AIrhythmRecoveryBroadcastIdentity>> Standalone,
            Dictionary<AIrhythmRecoveryBroadcastIdentity, HashSet<string>> Descriptions,
            string Culture);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TvAirRecordingHistoryDto[], CleanIndex> CleanIndexes = new();
        private readonly Dictionary<AIrhythmRecoveryBroadcastIdentity, HashSet<string>> _cleanDescriptions;
        private readonly HashSet<AIrhythmRecoveryBroadcastIdentity> _verifiedClean;
        private readonly Dictionary<(string Title, int Season), List<AIrhythmRecoveryBroadcastIdentity>> _standalone;
        private readonly Dictionary<(string Title, string Genre, int DurationSeconds),
            AIrhythmRecoveryBroadcastIdentity?> _identities = new();

        internal RecoveryResolutionIndex(IEnumerable<TvAirRecordingHistoryDto> cleanHistory,
            AIrhythmEvidenceIdentityContext? context = null)
        {
            _context = context ?? new AIrhythmEvidenceIdentityContext(
                new Dictionary<string, int[]>(), new Dictionary<string, int[]>(),
                new Dictionary<AIrhythmLocalWorkAliasKey, string>(),
                new Dictionary<string, string>(), new Dictionary<string, AIrhythmNormalizationPromotionEntry>());
            var index = context is null && cleanHistory is TvAirRecordingHistoryDto[] array
                ? CleanIndexes.GetValue(array, BuildCleanIndex) : BuildCleanIndex(cleanHistory);
            if (index.Culture != CultureInfo.CurrentCulture.Name) index = BuildCleanIndex(cleanHistory);
            _cleanDescriptions = index.Descriptions;
            _verifiedClean = index.Exact;
            _standalone = index.Standalone;
        }

        private CleanIndex BuildCleanIndex(IEnumerable<TvAirRecordingHistoryDto> cleanHistory)
        {
            var exact = new HashSet<AIrhythmRecoveryBroadcastIdentity>();
            var standalone = new Dictionary<(string Title, int Season), List<AIrhythmRecoveryBroadcastIdentity>>();
            var descriptions = new Dictionary<AIrhythmRecoveryBroadcastIdentity, HashSet<string>>();
            foreach (var cleanRecording in cleanHistory)
            {
                if (!AIrhythmRecoveryEvidencePolicy.IsVerifiedClean(cleanRecording)) continue;
                if (TryIdentity(cleanRecording, out var identity))
                {
                    if (identity.Form == "standalone" && Description(cleanRecording) is { Length: >= 16 } text)
                    {
                        if (!descriptions.TryGetValue(identity, out var texts))
                            descriptions[identity] = texts = new HashSet<string>(StringComparer.Ordinal);
                        texts.Add(text);
                    }
                    if (!exact.Add(identity) || identity.Form != "standalone") continue;
                    var key = (identity.CompleteTitle, identity.SeasonNumber);
                    if (!standalone.TryGetValue(key, out var matches)) standalone[key] = matches = new();
                    matches.Add(identity);
                }
                else foreach (var part in RangeIdentities(cleanRecording.ProgramTitle, ServiceIdentityOf(cleanRecording), cleanRecording.Genre))
                    exact.Add(part);
            }
            return new CleanIndex(exact, standalone, descriptions, CultureInfo.CurrentCulture.Name);
        }

        // Only an explicit continuous range proves which numbered episodes are present.
        // A damaged range never proves which individual part was damaged.
        internal IEnumerable<AIrhythmRecoveryBroadcastIdentity> RangeIdentities(
            string title, AIrhythmServiceIdentity service, string? genre, HashSet<int>? wanted = null)
        {
            if (AIrhythmDataState.ReadRecoveryRange(title) is not { } range
                || IsFilmGenre(genre) || TitleEvidence(title, _context).Form is "film" or "promotion"
                || !TryRecoverySeasonNumber(title, out var season)) yield break;
            for (int number = range.First; number <= range.Last; number++)
            {
                if (wanted is not null && !wanted.Contains(number)) continue;
                if (TryIdentity(range.TitleStem + " #" + number.ToString(CultureInfo.InvariantCulture),
                    "", service, 0, out var part) && part.Form == "series"
                    && part.EpisodeNumber == number && part.SeasonNumber == season)
                    yield return part;
            }
        }

        // Recording evidence is immutable for this evaluation. Programme observations
        // are only consulted for future offers, never to revoke a verified recording.
        private readonly HashSet<AIrhythmRecoveryBroadcastIdentity> _descriptionConflict = new();
        private readonly Dictionary<(string Title, int Season), List<AIrhythmRecoveryBroadcastIdentity>> _ambiguousTitles = new();
        private bool RequiresOfferDescription(AIrhythmRecoveryBroadcastIdentity key)
            => key.Form == "standalone" && _ambiguousTitles.TryGetValue((key.CompleteTitle, key.SeasonNumber), out var editions)
                && editions.Any(edition => Equivalent(edition, key));
        private readonly HashSet<(string Title, int Season, string Text)> _recordedDescriptions = new();
        private static string? ExactOfferText(string? summary, string? detail)
        {
            var raw = string.IsNullOrWhiteSpace(summary) ? detail : summary;
            return raw is not null && CompactIdentity(raw).Length >= 16 ? raw : null;
        }

        internal AIrhythmRecoveryBroadcastIdentity OfferSource(TvAirRecordingHistoryDto row,
            AIrhythmRecoveryBroadcastIdentity key)
        {
            if (!RequiresOfferDescription(key)) return key;
            return key with { OfferDescription = ExactOfferText(row.Summary, row.Detail) };
        }

        private readonly HashSet<string> _wanted = new(StringComparer.Ordinal);
        private readonly Dictionary<AIrhythmRecoveryBroadcastIdentity, HashSet<AIrhythmRecoveryBroadcastIdentity>> _linked = new();

        // Descriptions support offers only. Never use EPG-derived links to clear a defect.
        internal bool CanMatchOffer(AIrhythmRecoveryBroadcastIdentity source, AIrhythmRecoveryBroadcastIdentity target)
            => source.OfferDescription == target.OfferDescription
                && !_descriptionConflict.Contains(source) && !_descriptionConflict.Contains(target)
                && (Equivalent(source, target) || (_linked.TryGetValue(target, out var links) && links.Contains(source)));

        private static bool SimilarDescription(string left, string right)
        {
            if (left == right) return true;
            // Retain episode numbers and avoid a substring hit on boilerplate.
            if (Math.Min(left.Length, right.Length) < 16
                || !FixedRegex.Matches(left, @"\d+").Select(m => m.Value)
                    .SequenceEqual(FixedRegex.Matches(right, @"\d+").Select(m => m.Value))) return false;
            static HashSet<string> Triples(string text)
                => Enumerable.Range(0, text.Length - 2).Select(i => text.Substring(i, 3)).ToHashSet(StringComparer.Ordinal);
            var a = Triples(left);
            var b = Triples(right);
            return 2d * a.Count(b.Contains) / (a.Count + b.Count) >= 0.90;
        }
        private static bool Qualified(string title)
            => FixedRegex.IsMatch(title, @"\S+\s+\S+|「.+」|『.+』|【.+】");

        internal static bool Equivalent(AIrhythmRecoveryBroadcastIdentity a, AIrhythmRecoveryBroadcastIdentity b)
        {
            if (a == b) return true;
            if (a.Form != "standalone" || b.Form != a.Form || a.SeasonNumber != b.SeasonNumber
                || a.CompleteTitle != b.CompleteTitle || a.OfferDescription != b.OfferDescription) return false;
            var length = Math.Min(a.DurationSeconds, b.DurationSeconds);
            var delta = Math.Abs(a.DurationSeconds - b.DurationSeconds);
            return length > 0 && delta <= Math.Min(180, length / 20);
        }

        private static bool IsEditionUnspecified(AIrhythmRecoveryBroadcastIdentity id)
            => id.Form == "standalone" && !Qualified(id.CompleteTitle)
                && FixedRegex.IsMatch(id.CompleteTitle, @"^(?:毎日|毎週|本日|きょう|今日|今週)(?:の|放送)");

        internal void LearnAirings(IEnumerable<TvAirRecordingHistoryDto> rows,
            IEnumerable<TvAirProgramEventDto>? programmes = null)
        {
            if (programmes is null) return;
            var descriptions = new Dictionary<AIrhythmRecoveryBroadcastIdentity, (DateTimeOffset Start, string Text)>();
            void Observe(AIrhythmRecoveryBroadcastIdentity key, DateTimeOffset start,
                string? summary, string? detail, bool archived)
            {
                var text = CompactIdentity(string.IsNullOrWhiteSpace(summary) ? detail ?? string.Empty : summary);
                if (text.Length == 0 || (archived && text.Length < 16)) return;
                if (!descriptions.TryGetValue(key, out var first))
                    descriptions[key] = (start, text);
                else if (first.Start != start && !SimilarDescription(first.Text, text))
                    _descriptionConflict.Add(key);
            }
            foreach (var row in rows)
            {
                if (!RawRecording(row, out var key) || key.Form != "standalone") continue;
                _wanted.Add(key.CompleteTitle);
                if (ExactOfferText(row.Summary, row.Detail) is { } exact)
                    _recordedDescriptions.Add((key.CompleteTitle, key.SeasonNumber, exact));
                Observe(key, row.ScheduledStartTime == default ? row.Start : row.ScheduledStartTime,
                    row.Summary, row.Detail, archived: true);
            }
            if (_wanted.Count == 0) return;
            foreach (var programme in programmes)
            {
                if (string.IsNullOrWhiteSpace(programme.Title)
                    || !_wanted.Contains(StandaloneTitleKey(programme.Title))
                    || !RawEvent(programme, out var key)) continue;
                Observe(key, programme.Start, programme.Summary, programme.Detail, archived: false);
            }
            foreach (var conflict in _descriptionConflict)
            {
                var family = (conflict.CompleteTitle, conflict.SeasonNumber);
                if (!_ambiguousTitles.TryGetValue(family, out var editions)) _ambiguousTitles[family] = editions = new();
                editions.Add(conflict);
            }
            foreach (var group in descriptions.Where(x => !_descriptionConflict.Contains(x.Key) && x.Value.Text.Length >= 16)
                         .GroupBy(x => (x.Key.CompleteTitle, x.Key.SeasonNumber)))
            {
                foreach (var a in group)
                foreach (var b in group)
                {
                    if (a.Key == b.Key || a.Value.Start == b.Value.Start
                        || Math.Abs(a.Key.DurationSeconds - b.Key.DurationSeconds) > Math.Min(a.Key.DurationSeconds, b.Key.DurationSeconds) / 10
                        || !SimilarDescription(a.Value.Text, b.Value.Text)) continue;
                    if (!_linked.TryGetValue(a.Key, out var set)) _linked[a.Key] = set = new();
                    set.Add(b.Key);
                }
            }
        }

        private bool RawRecording(TvAirRecordingHistoryDto recording, out AIrhythmRecoveryBroadcastIdentity identity)
        {
            var start = recording.ScheduledStartTime == default ? recording.Start : recording.ScheduledStartTime;
            var seconds = (recording.End - start).TotalSeconds;
            var duration = seconds > 0 && seconds <= int.MaxValue ? (int)Math.Round(seconds) : 0;
            return TryIdentity(recording.ProgramTitle, recording.Genre, ServiceIdentityOf(recording), duration, out identity);
        }

        internal bool TryIdentity(TvAirRecordingHistoryDto recording, out AIrhythmRecoveryBroadcastIdentity identity)
            => RawRecording(recording, out identity);

        private bool RawEvent(TvAirProgramEventDto programme, out AIrhythmRecoveryBroadcastIdentity identity)
            => TryIdentity(programme.Title, programme.Genre, ServiceIdentityOf(programme),
                programme.DurationSeconds > 0 ? programme.DurationSeconds : (int)(programme.End - programme.Start).TotalSeconds,
                out identity);

        internal bool TryEventIdentity(TvAirProgramEventDto programme, out AIrhythmRecoveryBroadcastIdentity identity)
        {
            if (!RawEvent(programme, out identity)
                || (IsEditionUnspecified(identity) && !IsReplayTitle(programme.Title))) return false;
            if (!RequiresOfferDescription(identity))
                return true;
            var text = ExactOfferText(programme.Summary, programme.Detail);
            if (text is null || !_recordedDescriptions.Contains((identity.CompleteTitle, identity.SeasonNumber, text)))
                return false;
            identity = identity with { OfferDescription = text };
            return true;
        }

        private bool TryIdentity(string? title, string? genre, AIrhythmServiceIdentity service, int duration,
            out AIrhythmRecoveryBroadcastIdentity identity)
        {
            var key = (title ?? string.Empty, genre ?? string.Empty, RecoveryDurationSeconds(duration));
            if (!_identities.TryGetValue(key, out var cached))
            {
                cached = TryCanonicalRecoveryBroadcastIdentity(title, genre, service, _context, out var resolved, duration)
                    ? resolved : null;
                _identities.Add(key, cached);
            }
            identity = cached.GetValueOrDefault();
            return cached.HasValue;
        }

        internal bool IsResolved(AIrhythmRecoveryBroadcastIdentity identity)
            => !IsEditionUnspecified(identity) && (_verifiedClean.Contains(identity)
                || (identity.Form == "standalone"
                    && _standalone.TryGetValue((identity.CompleteTitle, identity.SeasonNumber), out var matches)
                    && matches.Any(x => Equivalent(x, identity))));

        private static string Description(TvAirRecordingHistoryDto row)
            => CompactIdentity(string.IsNullOrWhiteSpace(row.Summary) ? row.Detail ?? string.Empty : row.Summary);

        // A recurring title can have the same slot and duration every week.
        // Keep its episode evidence separate from the broader preference Work.
        internal bool ContentAgrees(TvAirRecordingHistoryDto row, AIrhythmRecoveryBroadcastIdentity identity)
        {
            if (identity.Form != "standalone"
                || !_standalone.TryGetValue((identity.CompleteTitle, identity.SeasonNumber), out var candidates))
                return true;
            var source = Description(row);
            var hasEvidence = false;
            foreach (var candidate in candidates)
            {
                if (!Equivalent(candidate, identity) || !_cleanDescriptions.TryGetValue(candidate, out var texts)) continue;
                if (source.Length < 16)
                {
                    if (texts.Count > 1) return false;
                    continue;
                }
                hasEvidence = true;
                if (texts.Contains(source) || texts.Any(text => SimilarDescription(text, source))) return true;
            }
            return !hasEvidence;
        }

        internal bool NeedsRecovery(TvAirRecordingHistoryDto recording)
            => AIrhythmRecoveryEvidencePolicy.IsDefective(recording)
                && (!TryIdentity(recording, out var identity) || !IsResolved(identity) || !ContentAgrees(recording, identity));
    }

    private static bool TryGetAliasCorroboratedRepeatedEpisodeNumber(
        string? title,
        AIrhythmServiceIdentity service,
        IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string>? workAliases,
        out string workKey,
        out int episodeNumber)
    {
        workKey = string.Empty;
        episodeNumber = 0;
        if (string.IsNullOrWhiteSpace(title) || workAliases is null)
            return false;

        // 作品識別 — Some broadcasters encode an episode number with programme-specific wording instead of a generic
        // #N / 第N話 marker. Never teach those words to the parser. Instead, only after useful user evidence has
        // already established a shorter Work alias, accept a numeric suffix when the same
        // non-year number is repeated at least twice in the alias remainder. Example shape: <canonical work> 14
        // ... 14. This is deliberately evidence-backed and cannot bootstrap its own alias because alias
        // construction calls the episode parser with workAliases=null.
        var fullKey = LocalWorkIdentityKey(title, preserveTrailingNumericDetail: true);
        if (fullKey.Length < 3)
            return false;

        var canonical = CanonicalizeLocalWorkKey(fullKey, service, workAliases);
        if (canonical.Length < 3
            || canonical.Length >= fullKey.Length
            || !fullKey.StartsWith(canonical, StringComparison.OrdinalIgnoreCase))
            return false;

        var remainder = fullKey[canonical.Length..];
        var matches = FixedRegex.Matches(remainder, @"[0-9]+");
        if (matches.Count < 2)
            return false;

        int? repeated = null;
        foreach (Match match in matches)
        {
            if (!int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value <= 0
                || value > 999
                || IsLikelyCalendarYear(value))
                return false;

            if (repeated is null)
                repeated = value;
            else if (repeated.Value != value)
                return false;
        }

        if (repeated is null)
            return false;

        workKey = canonical;
        episodeNumber = repeated.Value;
        return true;
    }

    private static bool HasAtLeastTwoAsciiDigitRuns(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        var runs = 0;
        var inRun = false;
        foreach (var ch in value)
        {
            var isDigit = ch is >= '0' and <= '9' or >= '０' and <= '９';
            if (isDigit)
            {
                if (!inRun && ++runs >= 2)
                    return true;
                inRun = true;
            }
            else
            {
                inRun = false;
            }
        }

        return false;
    }

    private static bool HasWorkBeforeExplicitEpisodeMarker(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var normalized = StripNonIdentityBroadcastAnnotations(value.Normalize(NormalizationForm.FormKC));
        var marker = FixedRegex.Match(
            normalized,
            @"(?:第\s*[0-9０-９]+\s*(?:話|回)|[#＃♯]\s*[0-9０-９]+|(?:episode|ep\.?)\s*[0-9０-９]+|[0-9０-９]+\s*話)",
            RegexOptions.IgnoreCase);
        if (!marker.Success) return false;

        var prefix = normalized[..marker.Index].Trim();
        if (prefix.Length == 0) return false;

        // 作品識別 — A remainder such as "第2期 第7話" or "Season 2 EP7" contains an episode marker, but the text before
        // it is only hierarchy metadata. In that shape the leading 【...】 block can still be the work title
        // itself, so never classify it as a broadcast container.
        var withoutHierarchyOnly = FixedRegex.Replace(
            prefix,
            @"(?:第\s*[0-9０-９]+\s*(?:期|シリーズ)|(?:season|series|part)\s*[0-9０-９]+|[0-9０-９]+(?:st|nd|rd|th)\s*season)",
            " ",
            RegexOptions.IgnoreCase);
        return withoutHierarchyOnly.Count(char.IsLetterOrDigit) >= 2;
    }

    private static string LocalWorkIdentityKey(
        string? title,
        bool preserveTrailingNumericDetail = false,
        bool allowLeadingContainerSeparation = false)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        if (IdentifyEdition(title) is { } season) return season.Key;

        // 作品識別 — ParseLeadingContainerParts normalizes and runs several regexes. A leading-container result is
        // impossible when the raw title contains no Japanese corner bracket at all, so ordinary titles go
        // straight to the canonical title parser.
        if (title.IndexOf('【') < 0)
            return EvidenceSeriesKey(title);

        var containerParts = ParseLeadingContainerParts(title);
        if (string.IsNullOrWhiteSpace(containerParts.Container))
            return EvidenceSeriesKey(title);

        // 作品識別 — A leading 【...】 block is ambiguous: it can be a broadcast container (e.g. a drama slot) or the
        // work title itself. Separate it only when the remainder independently contains a work before an
        // explicit episode marker, or when the caller has already corroborated a parenthesized Work sequence on
        // this exact service.
        var canSeparate = allowLeadingContainerSeparation
            || HasWorkBeforeExplicitEpisodeMarker(containerParts.Remainder)
            || IsExplicitLeadingBroadcastSlot(containerParts.Container, containerParts.Remainder);
        if (!canSeparate)
            return EvidenceSeriesKey(title);

        var work = preserveTrailingNumericDetail
            ? containerParts.Remainder
            : !string.IsNullOrWhiteSpace(containerParts.WorkCandidate)
                ? containerParts.WorkCandidate
                : containerParts.Remainder;
        return EvidenceSeriesKey(work);
    }

    private static string LocalWorkKey(
        string? title,
        AIrhythmServiceIdentity service,
        IReadOnlyDictionary<string, int[]> numericLocalValuesByService)
    {
        if (TryParseTrailingParenthesizedNumber(title, out var numericStem, out var numericValue)
            && numericValue > 0)
        {
            if (!IsLikelyCalendarYear(numericValue)
                && IsCorroboratedParenthesizedWorkSequence(title, service, numericLocalValuesByService))
            {
                var numericWorkKey = LocalWorkIdentityKey(numericStem, allowLeadingContainerSeparation: true);
                if (numericWorkKey.Length >= 3)
                    return numericWorkKey;
            }
            // 作品識別 — A year, installment number, or otherwise uncorroborated suffix remains part of local identity.
            // Work-stem collapse must remain corroborated.
            return LocalWorkIdentityKey(title, preserveTrailingNumericDetail: true);
        }
        return LocalWorkIdentityKey(title);
    }

    // 作品識別 — Interpret only an Episode that the canonical title parser already split away from Work. This
    // does not decide if an arbitrary number is an episode.
    private static bool TryGetCanonicalQuotedEpisodeNumber(string episode, out int number)
    {
        number = 0;
        if (episode.Length < 3)
            return false;
        var digits = episode[0] == '(' && episode[^1] == ')'
            ? episode.AsSpan(1, episode.Length - 2)
            : episode.StartsWith("第", StringComparison.Ordinal) && episode.EndsWith("夜", StringComparison.Ordinal)
                ? episode.AsSpan(1, episode.Length - 2)
                : ReadOnlySpan<char>.Empty;
        return digits.Length is >= 1 and <= 3
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number > 0;
    }

    private static bool TryBuildLocalEpisodeIdentity(
        string? title,
        AIrhythmServiceIdentity service,
        IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string>? workAliases,
        IReadOnlyDictionary<string, int[]>? numericEvidenceValuesByService,
        out AIrhythmLocalEpisodeIdentity identity)
    {
        var explicitEpisodeAnalysis = AnalyzeExplicitEpisode(
            title,
            includeTrailingParenthesizedStructure: numericEvidenceValuesByService is not null);
        var parenthesizedEpisodeCorroborated = !explicitEpisodeAnalysis.HasSingleEpisode
            && IsEvidenceCorroboratedParenthesizedEpisode(
                explicitEpisodeAnalysis, service, numericEvidenceValuesByService);
        return TryBuildLocalEpisodeIdentity(
            title,
            service,
            workAliases,
            explicitEpisodeAnalysis,
            parenthesizedEpisodeCorroborated,
            out identity);
    }

    private static bool TryBuildLocalEpisodeIdentity(
        string? title,
        AIrhythmServiceIdentity service,
        IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string>? workAliases,
        AIrhythmExplicitEpisodeAnalysis explicitEpisodeAnalysis,
        bool parenthesizedEpisodeCorroborated,
        out AIrhythmLocalEpisodeIdentity identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(title))
            return false;
        // A structural tournament day/segment is not a serialized story episode.
        // This gate shares the canonical parser with Work and the numeric history index.
        if (MayContainTournamentScheduleSuffix(title) && HasTournamentWorkBoundary(title)
            && HasParsedTournamentBroadcastSchedule(ParseCanonicalTitleParts(title)))
            return false;

        var isReplay = IsReplayTitle(title);
        if (explicitEpisodeAnalysis.HasSingleEpisode)
        {
            var explicitEpisode = explicitEpisodeAnalysis.EpisodeNumber;
            var workKey = CanonicalizeLocalWorkKey(LocalWorkIdentityKey(title), service, workAliases);
            if (workKey.Length < 3)
                return false;

            identity = new AIrhythmLocalEpisodeIdentity(
                workKey, explicitEpisode, isReplay, service);
            return true;
        }

        // 作品識別 — The canonical title parser owns structurally explicit quoted-subtitle episodes, including a
        // typed (N) and a "第N夜" installment. Consume its Work/Episode projection for continuity, instead of
        // inferring another episode or Work boundary in the learner.
        if (title is not null && (title.IndexOf('「') >= 0 || title.IndexOf('『') >= 0))
        {
            var parsed = ParseCanonicalTitleParts(title);
            if (TryGetCanonicalQuotedEpisodeNumber(parsed.Episode, out var quotedEpisode))
            {
                var quotedWorkKey = CanonicalizeLocalWorkKey(
                    IdentifyEdition(title)?.Key ?? CompactIdentity(parsed.Work), service, workAliases);
                if (quotedWorkKey.Length >= 3)
                {
                    identity = new AIrhythmLocalEpisodeIdentity(
                        quotedWorkKey, quotedEpisode, isReplay, service);
                    return true;
                }
            }
        }

        if (TryGetAliasCorroboratedRepeatedEpisodeNumber(
                title, service, workAliases, out var corroboratedWorkKey, out var corroboratedEpisode))
        {
            identity = new AIrhythmLocalEpisodeIdentity(
                corroboratedWorkKey, corroboratedEpisode, isReplay, service);
            return true;
        }

        // 録画実績・復旧 — A trailing parenthesized number is not an episode by EPG shape alone. Promote it only when
        // useful recording/reservation evidence already contains a neighboring number for
        // the same stable stem. This restores genuine episode sequences such as (9)/(10)/(11) without
        // reclassifying split sports broadcasts that have no user evidence.
        if (parenthesizedEpisodeCorroborated)
        {
            var numericWorkKey = CanonicalizeLocalWorkKey(
                LocalWorkIdentityKey(explicitEpisodeAnalysis.ParenthesizedStem, allowLeadingContainerSeparation: true),
                service,
                workAliases);
            if (numericWorkKey.Length >= 3)
            {
                identity = new AIrhythmLocalEpisodeIdentity(
                    numericWorkKey, explicitEpisodeAnalysis.ParenthesizedValue, isReplay, service);
                return true;
            }
        }

        return false;
    }

    private static bool TryBuildLocalEpisodeIdentityForContinuityCached(
        string? title,
        AIrhythmServiceIdentity service,
        AIrhythmEvidenceIdentityContext context,
        out AIrhythmLocalEpisodeIdentity identity)
    {
        var source = title ?? string.Empty;
        var cacheKey = new AIrhythmLocalEpisodeCacheKey(source, service);
        if (context.LocalEpisodeIdentities.TryGetValue(cacheKey, out var cached))
        {
            context.LocalEpisodeIdentityCacheHits++;
            identity = cached.Identity;
            return cached.HasIdentity;
        }

        // 推薦・学習 — Score comparisons use the shared provenance boundary.
        var hasQuotedStructuralEpisodeCandidate = (source.IndexOf('「') >= 0 || source.IndexOf('『') >= 0)
            && (source.IndexOf('(') >= 0 || source.IndexOf('（') >= 0
                || (source.IndexOf('第') >= 0 && source.IndexOf('夜') >= 0));
        var mayNeedEpisodeAnalysis = hasQuotedStructuralEpisodeCandidate || source.IndexOf('#') >= 0
            || source.IndexOf('＃') >= 0 || source.IndexOf('♯') >= 0
            || source.IndexOf('話') >= 0 || source.IndexOf('章') >= 0
            || source.IndexOf('回') >= 0
            || source.IndexOf('(') >= 0
            || source.IndexOf('（') >= 0
            || source.Contains("ep", StringComparison.OrdinalIgnoreCase)
            || HasAtLeastTwoAsciiDigitRuns(source);
        if (!mayNeedEpisodeAnalysis)
        {
            identity = default;
            context.LocalEpisodeIdentities[cacheKey] = new AIrhythmLocalEpisodeCacheValue(false, identity);
            context.LocalEpisodeIdentityCacheMisses++;
            return false;
        }

        // 保存・読込 — Only titles with an episode-shaped signal pay the full parser cost. Cache the negative result
        // as well so repeated EPG rows avoid both the prefilter and parser on later hits.
        var explicitEpisodeAnalysis = AnalyzeExplicitEpisode(source, includeTrailingParenthesizedStructure: true);
        var mayHaveAliasCorroboratedRepeatedEpisode = !explicitEpisodeAnalysis.HasSingleEpisode
            && HasAtLeastTwoAsciiDigitRuns(source);
        var mayHaveEvidenceCorroboratedParenthesizedEpisode = !explicitEpisodeAnalysis.HasSingleEpisode
            && IsEvidenceCorroboratedParenthesizedEpisode(
                explicitEpisodeAnalysis, service, context.NumericEvidenceValuesByService);
        if (!explicitEpisodeAnalysis.HasSingleEpisode
            && !mayHaveAliasCorroboratedRepeatedEpisode
            && !mayHaveEvidenceCorroboratedParenthesizedEpisode
            && !hasQuotedStructuralEpisodeCandidate)
        {
            identity = default;
            context.LocalEpisodeIdentities[cacheKey] = new AIrhythmLocalEpisodeCacheValue(false, identity);
            context.LocalEpisodeIdentityCacheMisses++;
            return false;
        }

        var hasIdentity = TryBuildLocalEpisodeIdentity(
            source,
            service,
            context.WorkAliases,
            explicitEpisodeAnalysis,
            mayHaveEvidenceCorroboratedParenthesizedEpisode,
            out identity);
        context.LocalEpisodeIdentities[cacheKey] = new AIrhythmLocalEpisodeCacheValue(hasIdentity, identity);
        context.LocalEpisodeIdentityCacheMisses++;
        return hasIdentity;
    }


    private static string CanonicalizeLocalWorkKey(
        string workKey,
        AIrhythmServiceIdentity service,
        IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string>? workAliases)
    {
        if (ProtectedEditionKey(workKey)) return workKey;
        if (workKey.Length == 0 || workAliases is null)
            return workKey;

        if (workAliases is WorkAliasTable families)
        {
            var source = new AIrhythmLocalWorkAliasKey(workKey);
            if (families.Disputed.Contains(source)) return workKey;
            if (families.Supported.Contains(source) && families.TryGetValue(source, out var boundary))
                return boundary;
        }
        var current = workKey;
        while (workAliases.TryGetValue(new AIrhythmLocalWorkAliasKey(current), out var canonical)
            && canonical.Length >= 3
            && canonical.Length < current.Length)
        {
            current = canonical;
        }
        // A verified abbreviation may expand once, never follow an expansion cycle.
        if (workAliases.TryGetValue(new AIrhythmLocalWorkAliasKey(current), out var expansion)
            && IsInteriorAbbreviation(current, expansion))
            return expansion;
        return current;
    }

    private static bool IsInteriorAbbreviation(string shortName, string full)
    {
        if (shortName.Length < 9 || full.Length < shortName.Length + 3
            || full.Length > 48 || !full.StartsWith(shortName[..4], StringComparison.Ordinal)
            || !full.EndsWith(shortName[^5..], StringComparison.Ordinal)) return false;
        var end = 4;
        while (end < shortName.Length - 5 && full[end] == shortName[end]) end++;
        return full.EndsWith(shortName[end..], StringComparison.Ordinal);
    }

    private static readonly Regex RecurringEditionSuffix = new(
        @"^(?:第?\s*[0-9一二三四五六七八九十]+\s*(?:期|部|シリーズ|シーズン)|(?:season|part|シーズン|シリーズ)\s*\d|20\d{2}年|劇場版|映画版)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool TryGetRecurringEvidencePrefix(string? title, out string prefixKey, out bool strongBoundary)
    {
        prefixKey = string.Empty;
        strongBoundary = false;
        if (string.IsNullOrWhiteSpace(title))
            return false;

        // Use the same aired Work boundary before learning a series alias.  A
        // separately advertised work is not evidence of a shared series prefix.
        var normalized = StripNonIdentityBroadcastAnnotations(
            AiredTitleEvidenceText(title).Normalize(NormalizationForm.FormKC)).Trim();
        if (normalized.Length == 0)
            return false;

        // 作品識別 — TvAIr-managed weekday suffix is not programme identity.
        normalized = FixedRegex.Replace(normalized, @"\s*[（(]\s*(?:月|火|水|木|金|土|日)\s*[）)]\s*$", " ").Trim();

        // 作品識別 — Explicit episode markers are already handled by Local Episode Identity. Never create a second
        // title-shortening path for those rows.
        if (FixedRegex.IsMatch(
                normalized,
                @"(?:第\s*[0-9０-９]+\s*(?:話|回)|[#＃♯]\s*[0-9０-９]+|(?:episode|ep\.?)\s*[0-9０-９]+|[0-9０-９]+\s*話)",
                RegexOptions.IgnoreCase))
            return false;

        // A programme headline boundary must be outside a quoted Work. Otherwise
        // punctuation or spaces in an official film/edition title become a false
        // recurring-series prefix and erase sequel/part identity.
        var boundary = -1;
        var quoteDepth = 0;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is '「' or '『')
            {
                quoteDepth++;
                continue;
            }
            if (normalized[i] is '」' or '』')
            {
                quoteDepth = Math.Max(0, quoteDepth - 1);
                continue;
            }
            if (quoteDepth != 0 || i == 0)
                continue;
            if (normalized[i] is '！' or '!' or '？' or '?' or '▼' or '▽')
            {
                // Internal punctuation may be part of the title. Continue to the
                // next complete boundary if this fragment cannot prove a Work.
                if (normalized[..i].Count(char.IsLetterOrDigit) < 5) continue;
                boundary = i;
                strongBoundary = true;
                break;
            }
            if (char.IsWhiteSpace(normalized[i]))
            {
                if (normalized[..i].Count(char.IsLetterOrDigit) < 5) continue;
                boundary = i;
                strongBoundary = false;
                break;
            }
        }

        if (boundary <= 0)
            return false;

        var prefix = normalized[..boundary].Trim().TrimEnd('～', '~', '・', '：', ':', '-', '－');
        var remainder = normalized[boundary..].Trim().TrimStart('！', '!', '？', '?', '▼', '▽', '～', '~', '・', '：', ':', '-', '－');
        if (prefix.Count(char.IsLetterOrDigit) < 5 || remainder.Count(char.IsLetterOrDigit) < 3)
            return false;

        if (RecurringEditionSuffix.IsMatch(remainder)) return false;
        prefixKey = EvidenceSeriesKey(prefix);
        var fullKey = EvidenceSeriesKey(normalized);
        if (prefixKey.Length < 5 || fullKey.Length - prefixKey.Length < 3)
        {
            prefixKey = string.Empty;
            strongBoundary = false;
            return false;
        }
        return true;
    }

    private static string LongestStableEvidencePrefix(IReadOnlyCollection<string> fullKeys, string initialPrefix)
    {
        if (fullKeys.Count < 2 || string.IsNullOrWhiteSpace(initialPrefix))
            return string.Empty;

        var ordered = fullKeys.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (ordered.Length < 2)
            return string.Empty;

        var common = ordered[0];
        for (var i = 1; i < ordered.Length && common.Length > 0; i++)
        {
            var other = ordered[i];
            var length = Math.Min(common.Length, other.Length);
            var j = 0;
            while (j < length && char.ToUpperInvariant(common[j]) == char.ToUpperInvariant(other[j]))
                j++;
            common = common[..j];
        }

        common = FixedRegex.Replace(common, @"[0-9０-９]+$", string.Empty).Trim();

        // 作品識別 — A longest-common-prefix cut can stop immediately after the Japanese ordinal introducer when
        // every evidence-backed variant continues with a different number, e.g. "...第1部..." / "...第2部...".  A
        // bare terminal "第" is not work identity; remove it only when all observed full keys prove that the next
        // character is numeric.  This keeps the rule evidence-backed and generic instead of introducing a
        // title-specific exception.
        if (common.EndsWith("第", StringComparison.Ordinal)
            && ordered.All(fullKey => fullKey.Length > common.Length && char.IsDigit(fullKey[common.Length])))
        {
            common = common[..^1].TrimEnd();
        }

        // 作品識別 — A stable text prefix must never end inside a numbered chapter/episode marker. Kanji numerals
        // have shared leading characters (第二十章 / 第二十一章), so a character-level LCP can falsely learn "第二十" as
        // part of the programme identity. Accept the boundary only when every observed variant has a *complete*
        // ordinal followed by its explicit episode/chapter unit, not a series/edition label.
        var partialOrdinal = FixedRegex.Match(common, @"第[一二三四五六七八九十百千零〇0-9]+$");
        if (partialOrdinal.Success
            && ordered.All(fullKey =>
                fullKey.Length > partialOrdinal.Index
                && FixedRegex.IsMatch(fullKey[partialOrdinal.Index..],
                    @"^第[一二三四五六七八九十百千零〇0-9]+(?:章|話)(?=$|[^一二三四五六七八九十百千零〇0-9])")))
        {
            common = common[..partialOrdinal.Index].TrimEnd();
        }

        if (common.Length < initialPrefix.Length)
            return string.Empty;

        // 作品識別 — Never collapse to a bare scheduling/container prefix when the evidence-backed variants share a
        // longer stable programme identity.  This keeps e.g. a broadcast slot plus an actual work title intact,
        // without any title-specific deny list.
        return common;
    }

    // A boundary belongs to a complete title token. Retain all eligible
    // boundaries, not only the first space. No title dictionary is needed.
    private sealed class WorkAliasTable : Dictionary<AIrhythmLocalWorkAliasKey, string>
    {
        internal readonly BoundaryModel Boundaries = new();
        internal readonly HashSet<AIrhythmLocalWorkAliasKey> Supported = new();
        internal readonly HashSet<AIrhythmLocalWorkAliasKey> Disputed = new();
        internal readonly HashSet<AIrhythmLocalWorkAliasKey> Roots = new();

        internal void Seal()
        {
            // All alias producers share the same recorded-title competition test.
            if (Boundaries.CompetingRoots.Count != 0)
                foreach (var key in this.Where(pair => Boundaries.CompetingRoots.Contains(pair.Value))
                    .Select(pair => pair.Key).ToArray())
                {
                    Remove(key);
                    Supported.Remove(key);
                }
            foreach (var raw in Boundaries.AttachmentWitnesses)
            {
                var source = new AIrhythmLocalWorkAliasKey(EvidenceSeriesKey(raw));
                if (!ContainsKey(source) && Boundaries.AttachedHeadline(raw) is { } heading)
                    Bind(source, heading);
            }
            Boundaries.AttachmentWitnesses.Clear();
            // Later episode or abbreviation proposals must not turn an
            // accepted destination into another source. Rebuild per snapshot.
            foreach (var key in Disputed)
            {
                Boundaries.Conflicts.Add(key.WorkKey);
                Remove(key);
            }
            foreach (var key in Supported)
                if (TryGetValue(key, out var target)) Roots.Add(new(target));
            foreach (var root in Roots)
            {
                Remove(root);
                Supported.Remove(root);
            }
        }

        internal void Bind(AIrhythmLocalWorkAliasKey key, string head)
        {
            if (head.Length < 5 || head.Length >= key.WorkKey.Length || Disputed.Contains(key)) return;
            if (TryGetValue(key, out var prior) && prior != head)
            {
                Remove(key);
                Supported.Remove(key);
                Disputed.Add(key);
                return;
            }
            this[key] = head;
            Supported.Add(key);
        }
    }

    private sealed record BoundarySample(string Work, string[] Heads, string First, bool Strong, bool Complete = false, bool ProjectOnly = false);
    // Reconcile an earlier grouping only for the original recorded title.
    // A previously valid boundary may disappear as the observed variants change.
    private static bool HasRecordedBoundary(string? raw)
        => !string.IsNullOrWhiteSpace(raw) && raw.Length <= 384
            && raw.IndexOfAny(BoundaryCharacters) >= 0 && ReadBoundarySample(raw).Heads.Length > 0;

    private static readonly char[] BoundaryCharacters = " !?▼▽◆◇★☆■●◎▶|:~〜／/　！？：".ToCharArray();
    private static readonly AIrhythmTitleTransformCache<string, BoundarySample> BoundarySamples = new();
    private static readonly Regex EditionInTail = new(
        @"(?:第?\s*[0-9一二三四五六七八九十]+\s*(?:期|部|シリーズ|シーズン)|(?:season|part|シーズン|シリーズ)\s*[0-9]|(?:19|20)[0-9]{2}(?![0-9])|劇場版|映画版|特別編|総集編|スペシャル|ダイジェスト|メイキング|(?:^|\s)SP(?:\s|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static BoundarySample ReadBoundarySample(string raw)
        => BoundarySamples.GetOrAdd(raw, raw.Length, static title =>
        {
            var work = EvidenceSeriesKey(title);
            var none = new BoundarySample(work, Array.Empty<string>(), "", false);
            if (work.Length < 6 || title.Length > 384 || IdentifyEdition(title) is not null
                || BroadcastForm(title) is "promotion" or "film") return none;
            var text = NormalizeCanonicalWhitespace(StripNonIdentityBroadcastAnnotations(
                AiredTitleEvidenceText(title).Normalize(NormalizationForm.FormKC)));
            var parts = ParseCanonicalTitleParts(text);
            if (parts.Episode.Length != 0 || parts.Event.Length != 0
                || parts.Part.Length != 0 || parts.SeasonOrEdition.Length != 0
                || parts.BroadcastAttribute.StartsWith("derived:", StringComparison.Ordinal)) return none;
            var heads = new List<string>();
            var depth = 0;
            for (var i = 0; i < text.Length && i <= 96; i++)
            {
                var ch = text[i];
                if ("「『【([".Contains(ch)) { depth++; continue; }
                if ("」』】)]".Contains(ch)) { depth = Math.Max(0, depth - 1); continue; }
                if (depth != 0 || i < 5 || !BoundaryCharacters.Contains(ch)) continue;
                var head = CompactIdentity(text[..i]);
                if (head.Length < 5 || head.Length >= work.Length || !head.Any(char.IsLetter)
                    || !work.StartsWith(head, StringComparison.Ordinal) || heads.Contains(head)) continue;
                var tail = text[(i + 1)..].Trim();
                if (tail.Length == 0 || EditionInTail.IsMatch(tail) || RecurringEditionSuffix.IsMatch(tail)
                    || LooksLikeBroadcastContainerLabel(text[..i]) || !tail.Any(char.IsLetterOrDigit)) continue;
                heads.Add(head);
            }
            // A stage inside an editorial headline may use an established
            // family but cannot vote for shortening an independent event.
            var projectOnly = parts.Stage.Length != 0;
            var complete = !projectOnly && heads.Count == 0 && work.Length is >= 9 and <= 48
                && work.All(char.IsLetter) && !EditionInTail.IsMatch(work)
                && ClassifyDerivedProgramRelation(text) == AIrhythmDerivedProgramRelation.None
                && !FixedRegex.IsMatch(work, @"(?:特別|再放送|シーズン|シリーズ|前編|後編|完全版|番外編|続編|特番)");
            if (TryGetRecurringEvidencePrefix(title, out var prefixKey, out var strongBoundary)
                && heads.Contains(prefixKey))
                return new(work, heads.ToArray(), prefixKey, strongBoundary, complete, projectOnly);
            return new(work, heads.ToArray(), "", false, complete, projectOnly);
        });

    // Title evidence is independent of the transport, station and schedule.
    // Each distinct normalized title casts at most one vote per candidate.
    private sealed record SpanSet(string Work, string[] Parts, bool Complete, bool ProjectOnly)
    {
        internal string Headline { get; init; } = "";
        internal string[] ProjectionOnly { get; init; } = Array.Empty<string>();
    }

    // A changed headline can begin without punctuation. Keep these hypotheses
    // out of training so a single decorated title cannot corroborate itself.
    private static string[] CandidateCuts(string work, string text)
    {
        var cuts = new List<string>();
        var n = 0;
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c)) continue;
            if (n >= work.Length || char.ToLowerInvariant(c) != work[n]) break;
            if (n >= 5 && char.IsDigit(c) && char.IsLetter(work[n - 1]))
            {
                var tail = work[n..];
                var firstLetter = 0;
                while (firstLetter < tail.Length && char.IsDigit(tail[firstLetter])) firstLetter++;
                var content = tail[firstLetter..];
                if (content.Length >= 3 && content.Any(char.IsLetter)
                    && !RecurringEditionSuffix.IsMatch(tail) && !EditionInTail.IsMatch(content)
                    && !content.StartsWith("話", StringComparison.Ordinal)
                    && !content.StartsWith("巻", StringComparison.Ordinal))
                    cuts.Add(work[..n]);
            }
            n++;
        }
        return cuts.ToArray();
    }

    private static string? ResolveSpan(SpanSet row, HashSet<string> heads, HashSet<string> learned)
    {
        // A whole observed name competes with its internal cuts as well.
        if (heads.Contains(row.Work) || learned.Contains(row.Work)) return null;
        var ordinary = Choose(row, heads);
        if (ordinary is not null || row.Parts.Any(heads.Contains))
            return ordinary;
        string? match = null;
        foreach (var cut in row.ProjectionOnly)
            if (learned.Contains(cut) && (match is null || cut.Length > match.Length)) match = cut;
        return match;
    }
    private static readonly AIrhythmTitleTransformCache<string, SpanSet> TitleSpans = new();
    private static SpanSet ExtractTitleSpans(string title)
        => TitleSpans.GetOrAdd(title, title.Length, static raw =>
        {
            var sample = ReadBoundarySample(raw);
            var work = sample.Work;
            var empty = new SpanSet(work, Array.Empty<string>(), false, true);
            if (work.Length < 5 || raw.Length > 384 || IdentifyEdition(raw) is not null
                || BroadcastForm(raw) is "promotion" or "film"
                || MustPreserveCompleteWorkIdentity(raw, false)) return empty;
            var parsed = ParseCanonicalTitleParts(raw);
            if (parsed.Event.Length != 0 || parsed.Part.Length != 0
                || parsed.SeasonOrEdition.Length != 0 || parsed.Episode.Length != 0
                || parsed.BroadcastAttribute.StartsWith("derived:", StringComparison.Ordinal)) return empty;
            var text = NormalizeCanonicalWhitespace(StripNonIdentityBroadcastAnnotations(
                AiredTitleEvidenceText(raw).Normalize(NormalizationForm.FormKC)));
            var spans = new HashSet<string>(sample.Heads, StringComparer.Ordinal);
            var offsets = new List<int> { 0 };
            var depth = 0;
            var letters = 0;
            foreach (var ch in text)
            {
                if (char.IsLetterOrDigit(ch)) letters++;
                else if ("「『【([".Contains(ch)) depth++;
                else if ("」』】)]".Contains(ch)) depth = Math.Max(0, depth - 1);
                else if (depth == 0 && BoundaryCharacters.Contains(ch) && letters > offsets[^1]
                    && letters < work.Length) offsets.Add(letters);
            }
            // Both ends must be real boundaries, never an arbitrary common fragment.
            // Very long descriptions only supply the already parsed leading candidates.
            if (offsets.Count <= 16 && CompactIdentity(text).StartsWith(work, StringComparison.Ordinal))
            {
                offsets.Add(work.Length);
                for (var i = 1; i < offsets.Count - 1; i++)
                {
                    var left = work[..offsets[i]];
                    if (EditionInTail.IsMatch(left) || left.Any(char.IsDigit)) continue;
                    for (var j = i + 1; j < offsets.Count; j++)
                    {
                        if (offsets[j] - offsets[i] < 5) continue;
                        var name = work[offsets[i]..offsets[j]];
                        if (!name.Any(char.IsLetter) || EditionInTail.IsMatch(work[offsets[j]..])
                            || LooksLikeBroadcastContainerLabel(name)) continue;
                        spans.Add(name);
                    }
                }
            }
            var original = StripNonIdentityBroadcastAnnotations(raw.Normalize(NormalizationForm.FormKC));
            var headline = CompactIdentity(original);
            return new SpanSet(work, spans.ToArray(), sample.Complete, sample.ProjectOnly)
            {
                Headline = headline.StartsWith(work, StringComparison.Ordinal) && headline.Length > work.Length
                    ? headline : "",
                ProjectionOnly = CandidateCuts(work, original)
            };
        });

    private sealed class SpanIndex
    {
        internal readonly Dictionary<string, SpanSet> Rows = new(StringComparer.Ordinal);
        // Reference counts permit removal of one spelling without withdrawing
        // another spelling which has the same compact Work.
        internal readonly Dictionary<string, Dictionary<string, int>> Postings = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, int> Exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BoundaryProof> assessments = new(StringComparer.Ordinal);
        internal BoundaryProof Assess(string root, Dictionary<string, int> names)
        {
            if (assessments.TryGetValue(root, out var cached)) return cached;
            return assessments[root] = ValidateBoundary(root, names.Keys);
        }

        // Different raw headlines may already share a parsed key. Preserve
        // that diversity across incremental additions and withdrawals.
        private readonly Dictionary<string, Dictionary<string, int>> Headlines = new(StringComparer.Ordinal);

        internal void Change(string raw, int delta)
        {
            var row = delta > 0 ? ExtractTitleSpans(raw) : Rows[raw];
            if (delta > 0) Rows.Add(raw, row); else Rows.Remove(raw);
            if (row.ProjectOnly) return;
            static void Adjust(Dictionary<string, int> map, string key, int change)
            {
                var count = map.GetValueOrDefault(key) + change;
                if (count > 0) map[key] = count; else map.Remove(key);
            }
            Adjust(Exact, row.Work, delta);
            if (row.Headline.Length > 0)
            {
                if (!Headlines.TryGetValue(row.Work, out var variants))
                    Headlines[row.Work] = variants = new(StringComparer.Ordinal);
                Adjust(variants, row.Headline, delta);
                if (variants.Count == 0) Headlines.Remove(row.Work);
            }
            foreach (var part in row.Parts)
            {
                if (!Postings.TryGetValue(part, out var names)) Postings[part] = names = new(StringComparer.Ordinal);
                var before = names.Count;
                Adjust(names, row.Work, delta);
                if (names.Count != before) assessments.Remove(part);
                if (names.Count == 0) Postings.Remove(part);
            }
        }

        internal Dictionary<string, string> Resolve(HashSet<string> learned)
        {
            var heads = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (part, names) in Postings)
            {
                if (Exact.ContainsKey(part)) heads.Add(part);
                // Independent variants, not the number of copies, establish a span.
                if (names.Count < 2) continue;
                var leading = names.Keys.All(x => x.StartsWith(part, StringComparison.Ordinal));
                if (leading)
                {
                    // A shared first character of unrelated subtitles is not a
                    // title boundary. Require an observed whole key or a common
                    // cut in all variants, irrespective of the token's length.
                    var longer = LongestStableEvidencePrefix(names.Keys, part);
                    if (longer.Length > part.Length && (Exact.ContainsKey(longer)
                        || (Postings.TryGetValue(longer, out var witnesses)
                            && names.Keys.All(witnesses.ContainsKey)))) continue;
                }
                var first = names.Keys.First();
                var at = first.IndexOf(part, StringComparison.Ordinal);
                if (at < 0) continue;
                var left = first[..at];
                var right = first[(at + part.Length)..];
                var variesLeft = left.Length == 0;
                var variesRight = right.Length == 0;
                foreach (var name in names.Keys)
                {
                    var position = name.IndexOf(part, StringComparison.Ordinal);
                    if (position < 0) continue;
                    variesLeft |= !name.AsSpan(0, position).SequenceEqual(left.AsSpan());
                    variesRight |= !name.AsSpan(position + part.Length).SequenceEqual(right.AsSpan());
                }
                if (variesLeft && variesRight)
                {
                    heads.Add(part);
                    if (leading) learned.Add(part);
                }
            }
            foreach (var (root, variants) in Headlines)
            {
                var initial = variants.Keys.First()[root.Length];
                if (variants.Keys.Any(x => x[root.Length] != initial)
                    || (Postings.TryGetValue(root, out var other)
                        && other.Keys.Any(x => x.Length > root.Length && x.StartsWith(root, StringComparison.Ordinal)
                            && x[root.Length] != initial)))
                    learned.Add(root);
            }
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var disputed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in Rows.Values)
            {
                var best = ResolveSpan(row, heads, learned);
                if (best is null || disputed.Contains(row.Work)) continue;
                if (!result.TryAdd(row.Work, best) && result[row.Work] != best)
                {
                    result.Remove(row.Work);
                    disputed.Add(row.Work);
                }
            }
            return result;
        }
    }

    private static string? Choose(SpanSet row, HashSet<string> heads)
    {
        string? best = null;
        foreach (var part in row.Parts)
            if (heads.Contains(part) && (best is null || part.Length > best.Length)) best = part;
        if (best is not null)
            foreach (var part in row.Parts)
                if (heads.Contains(part) && !best.Contains(part, StringComparison.Ordinal)) return null;
        return best;
    }

    private static readonly object FamilyGate = new();
    private static LiteralCorpus RecordedLiterals = new();
    // The admitted history array is replaced on every change to recording facts.
    private static WeakReference<TvAirRecordingHistoryDto[]>? IndexedHistory;
    private static SpanIndex RecordedTitles = new();
    private static EpisodeCorpus RecordedEpisodeStems = new();
    internal static void ClearFamilyEvidence()
    {
        lock (FamilyGate) { IndexedHistory = null; RecordedTitles = new(); RecordedLiterals = new(); RecordedEpisodeStems = new(); }
    }

    private static void ProjectTitles(AIrhythmRuntimeSnapshot snapshot, WorkAliasTable aliases)
    {
        var pending = new HashSet<string>(StringComparer.Ordinal);
        static void Observe(HashSet<string> target, string? title, string? recordedGenre = null)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 384
                || MustPreserveCompleteWorkIdentity(title, BroadcastForm(title) == "film", recordedGenre)) return;
            target.Add(title);
        }
        var approved = new HashSet<string>(StringComparer.Ordinal);
        var learned = new HashSet<string>(StringComparer.Ordinal);
        lock (FamilyGate)
        {
            var index = RecordedTitles;
            void ChangeRecorded(string raw, int delta)
            {
                index.Change(raw, delta);
                RecordedEpisodeStems.Change(raw, delta);
                RecordedLiterals.Change(raw, delta);
            }
            var view = snapshot.History as TvAirRecordingHistoryDto[];
            if (view is null || IndexedHistory is null || !IndexedHistory.TryGetTarget(out var previous)
                || !ReferenceEquals(previous, view))
            {
                IndexedHistory = null;
                var recorded = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in snapshot.History)
                    if (AIrhythmDataState.IsUsefulHistory(item)) Observe(recorded, item.ProgramTitle, item.Genre);
                foreach (var raw in index.Rows.Keys.Where(t => !recorded.Contains(t)).ToArray()) ChangeRecorded(raw, -1);
                foreach (var raw in recorded)
                    if (!index.Rows.ContainsKey(raw)) ChangeRecorded(raw, 1);
                if (view is not null) IndexedHistory = new(view);
            }
            foreach (var item in snapshot.Reservations)
                if (AIrhythmDataState.IsUsefulReservation(item) && ReservationEvidenceWeight(item) > 0
                    && !index.Rows.ContainsKey(item.ProgramTitle)) Observe(pending, item.ProgramTitle);
            // Only completed recordings validate a boundary. Pending reservations
            // remain temporary and are always removed by the finally block.
            aliases.Boundaries.Learn(index, aliases.Boundaries.Titles);
            RecordedEpisodeStems.Project(aliases.Boundaries);
            RecordedLiterals.Project(aliases.Boundaries);
            try
            {
                foreach (var raw in pending) index.Change(raw, 1);
                foreach (var (name, part) in index.Resolve(learned))
                {
                    aliases.Bind(new(name), part);
                    if (!learned.Contains(part) || index.Postings.ContainsKey(part)) approved.Add(part);
                }
                // Short interior omissions require a unique longer title with
                // independently varying original headlines. No date or channel vote.
                foreach (var group in index.Rows.Where(x => x.Value.Complete)
                    .GroupBy(x => x.Value.Work[..4] + x.Value.Work[^5..]))
                {
                    var names = group.GroupBy(x => x.Value.Work).ToArray();
                    if (names.Length != 2) continue;
                    var full = names.MaxBy(x => x.Key.Length)!;
                    var shorter = names.First(x => x.Key != full.Key);
                    if (!IsInteriorAbbreviation(shorter.Key, full.Key)
                        || aliases.ContainsKey(new(full.Key))
                        || !full.Select(x => CompactIdentity(StripNonIdentityBroadcastAnnotations(
                            x.Key.Normalize(NormalizationForm.FormKC)))).Distinct().Skip(1).Any()) continue;
                    aliases.TryAdd(new(shorter.Key), full.Key);
                }
            }
            finally
            {
                foreach (var raw in pending)
                    if (index.Rows.ContainsKey(raw)) index.Change(raw, -1);
            }
        }
        if (approved.Count == 0 && learned.Count == 0) return;
        var anchors = approved.Concat(learned).Select(x => x[..5]).ToHashSet(StringComparer.Ordinal);
        var initials = anchors.Select(x => x[0]).ToHashSet();
        foreach (var item in snapshot.Events)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 384) continue;
            var work = EvidenceSeriesKey(item.Title);
            if (work.Length <= 5 || aliases.ContainsKey(new(work))) continue;
            for (var i = 0; i <= work.Length - 5; i++)
            {
                if (!initials.Contains(work[i]) || !anchors.Contains(work.Substring(i, 5))) continue;
                if (MustPreserveCompleteWorkIdentity(item.Title, false, item.Genre)) break;
                var row = ExtractTitleSpans(item.Title);
                var head = ResolveSpan(row, approved, learned);
                if (head is not null) aliases.Bind(new(work), head);
                break;
            }
        }
    }

    private static IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string> BuildLocalWorkAliases(
        AIrhythmRuntimeSnapshot snapshot,
        IReadOnlyDictionary<string, int[]> numericLocalValuesByService)
    {
        var episodesByWork = new Dictionary<AIrhythmLocalWorkAliasKey, HashSet<int>>();

        void Observe(string? title, AIrhythmServiceIdentity service)
        {
            if (!TryBuildLocalEpisodeIdentity(
                    title,
                    service,
                    workAliases: null,
                    numericEvidenceValuesByService: null,
                    out var identity))
                return;


            var key = new AIrhythmLocalWorkAliasKey(identity.WorkKey);
            if (!episodesByWork.TryGetValue(key, out var episodes))
            {
                episodes = new HashSet<int>();
                episodesByWork[key] = episodes;
            }
            episodes.Add(identity.EpisodeNumber);
        }

        // 作品識別 — Alias candidates come only from useful user evidence. Parenthesized-number Episode
        // corroboration is intentionally not used while aliases are being learned, preventing a candidate from
        // bootstrapping its own Work alias.
        foreach (var item in snapshot.History)
        {
            if (AIrhythmDataState.IsUsefulHistory(item))
                Observe(item.ProgramTitle, ServiceIdentityOf(item));
        }
        foreach (var item in snapshot.Reservations)
        {
            if (AIrhythmDataState.IsUsefulReservation(item) && ReservationEvidenceWeight(item) > 0)
                Observe(item.ProgramTitle, ServiceIdentityOf(item));
        }

        var keys = episodesByWork.Keys
            .Where(key => key.WorkKey.Length >= 3)
            .OrderByDescending(key => key.WorkKey.Length)
            .ToArray();
        var aliases = new WorkAliasTable();

        // Probe only observed suffix lengths. The inverse episode index avoids
        // comparing every historic series with every other series.
        var suffixEpisodes = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            if (ProtectedEditionKey(key.WorkKey)) continue;
            if (!suffixEpisodes.TryGetValue(key.WorkKey, out var numbers))
                suffixEpisodes[key.WorkKey] = numbers = new HashSet<int>();
            numbers.UnionWith(episodesByWork[key]);
        }
        foreach (var longer in keys)
        {
            if (ProtectedEditionKey(longer.WorkKey) || EditionInTail.IsMatch(longer.WorkKey)) continue;
            for (var offset = 2; offset <= longer.WorkKey.Length - 3; offset++)
            {
                var suffix = longer.WorkKey[offset..];
                if (!suffixEpisodes.TryGetValue(suffix, out var numbers)) continue;
                if (!episodesByWork[longer].Any(ep => numbers.Contains(ep)
                    || numbers.Contains(ep - 1) || numbers.Contains(ep + 1)
                    || numbers.Contains(ep - 2) || numbers.Contains(ep + 2))) continue;
                aliases[longer] = suffix;
                break;
            }
        }

        ProjectTitles(snapshot, aliases);

        // Numbered titles share the same dictionary across all broadcasts.
        var numberedWorkEpisodes = new Dictionary<AIrhythmLocalWorkAliasKey, HashSet<int>>();
        var numberedWorkText = new Dictionary<AIrhythmLocalWorkAliasKey, string>();
        // EPG is an application target; only completed recordings and useful reservations prove a series.
        var selectedNumberedWorkEpisodes = new Dictionary<AIrhythmLocalWorkAliasKey, HashSet<int>>();
        var selectedNumberedWorkText = new Dictionary<AIrhythmLocalWorkAliasKey, string>();

        void ObserveNumberedEpisode(string? title, AIrhythmServiceIdentity service, bool selectedEvidence)
        {
            if (string.IsNullOrWhiteSpace(title)
                || (title.IndexOf('#') < 0 && title.IndexOf('＃') < 0 && title.IndexOf('♯') < 0)
                || BroadcastForm(title) is "promotion" or "film")
                return;
            var parts = ParseCanonicalTitleParts(title);
            var marker = FixedRegex.Match(parts.Episode, @"^[#＃♯]\s*(?<number>[0-9]{1,3})$",
                RegexOptions.CultureInvariant);
            if (!marker.Success || !int.TryParse(marker.Groups["number"].Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var episodeNumber)
                || episodeNumber <= 0 || episodeNumber > 999)
                return;
            var rawWork = NormalizeCanonicalWhitespace(parts.Work).Trim();
            if (rawWork.Count(char.IsLetterOrDigit) < 4) return;
            var workKey = EpisodeStem(rawWork);
            if (workKey.Length < 4) return;
            var key = new AIrhythmLocalWorkAliasKey(workKey);
            if (!numberedWorkEpisodes.TryGetValue(key, out var episodes))
                numberedWorkEpisodes[key] = episodes = new HashSet<int>();
            episodes.Add(episodeNumber);
            numberedWorkText.TryAdd(key, rawWork);
            if (selectedEvidence)
            {
                if (!selectedNumberedWorkEpisodes.TryGetValue(key, out var selectedEpisodes))
                    selectedNumberedWorkEpisodes[key] = selectedEpisodes = new HashSet<int>();
                selectedEpisodes.Add(episodeNumber);
                selectedNumberedWorkText.TryAdd(key, rawWork);
            }
        }

        foreach (var item in snapshot.Events)
        {
            aliases.Boundaries.CompareSpelling(item.Title, item.Genre);
            ObserveNumberedEpisode(item.Title, ServiceIdentityOf(item), selectedEvidence: false);
        }
        foreach (var item in snapshot.History)
            if (AIrhythmDataState.IsUsefulHistory(item))
                ObserveNumberedEpisode(item.ProgramTitle, ServiceIdentityOf(item), selectedEvidence: true);
        foreach (var item in snapshot.Reservations)
            if (AIrhythmDataState.IsUsefulReservation(item) && ReservationEvidenceWeight(item) > 0)
                ObserveNumberedEpisode(item.ProgramTitle, ServiceIdentityOf(item), selectedEvidence: true);

        foreach (var (longKey, longEpisodes) in numberedWorkEpisodes)
        {
            if (aliases.ContainsKey(longKey)) continue;
            var fullTitle = numberedWorkText[longKey];
            string? matchedShortKey = null;
            var ambiguous = false;
            for (var space = fullTitle.IndexOf(' '); space >= 0;
                 space = fullTitle.IndexOf(' ', space + 1))
            {
                var baseTitle = fullTitle[..space];
                var trailingText = fullTitle[(space + 1)..];
                if (baseTitle.Count(char.IsLetterOrDigit) < 4
                    || trailingText.Count(char.IsLetterOrDigit) < 8)
                    continue;
                var shortKey = CompactIdentity(baseTitle);
                if (shortKey.Length < 4 || shortKey.Length >= longKey.WorkKey.Length || EditionInTail.IsMatch(trailingText)) continue;
                var shortAliasKey = new AIrhythmLocalWorkAliasKey(shortKey);
                if (!numberedWorkEpisodes.TryGetValue(shortAliasKey, out var shortEpisodes)
                    || !shortEpisodes.Any(shortEpisode => longEpisodes.Any(longEpisode =>
                        longEpisode != shortEpisode && Math.Abs(longEpisode - shortEpisode) <= 2)))
                    continue;
                if (matchedShortKey is not null && !string.Equals(matchedShortKey, shortKey, StringComparison.OrdinalIgnoreCase))
                {
                    ambiguous = true;
                    break;
                }
                matchedShortKey = shortKey;
            }
            if (!ambiguous && matchedShortKey is not null)
                aliases[longKey] = matchedShortKey;
        }

        // A pair of independently selected neighboring #N episodes may reveal a
        // stable multi-word Work even when neither recorded title is the bare series name. EPG-only
        // variants cannot teach this boundary. Project verified aliases to every current episode through
        // the existing WorkAliases authority, shared by scoring, learning, dashboard and continuity.
        if (selectedNumberedWorkEpisodes.Count != 0)
        {
            // Index complete boundaries by episode. At most two distinct witnesses
            // are needed to find one that is not the current title.
            var witnesses = new Dictionary<(string Prefix, int Episode), (string First, string? Other)>();
            var supportedPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in selectedNumberedWorkEpisodes)
            {
                var text = selectedNumberedWorkText[row.Key];
                for (var end = text.IndexOf(' '); end >= 0; end = text.IndexOf(' ', end + 1))
                {
                    var prefix = text[..end];
                    if (!MatchesEvidenceBackedNumberedSeriesPrefix(text, prefix)) continue;
                    var folded = prefix.ToUpperInvariant();
                    foreach (var number in row.Value)
                    {
                        for (var neighbor = number - 2; neighbor <= number + 2; neighbor++)
                        {
                            if (neighbor == number || !witnesses.TryGetValue((folded, neighbor), out var prior)) continue;
                            var other = string.Equals(text, prior.First, StringComparison.OrdinalIgnoreCase)
                                ? prior.Other : prior.First;
                            if (other is null) continue;
                            var shared = SharedNumberedProgrammePrefix(text, other);
                            if (shared.Length > 0) supportedPrefixes.Add(shared);
                        }
                        if (!witnesses.TryGetValue((folded, number), out var pair))
                            witnesses[(folded, number)] = (text, null);
                        else if (pair.Other is null && !string.Equals(text, pair.First, StringComparison.OrdinalIgnoreCase))
                            witnesses[(folded, number)] = (pair.First, text);
                    }
                }
            }
            foreach (var entry in numberedWorkText)
            {
                if (aliases.ContainsKey(entry.Key)) continue;
                for (var end = entry.Value.LastIndexOf(' '); end > 0; end = entry.Value.LastIndexOf(' ', end - 1))
                {
                    var prefix = entry.Value[..end];
                    if (!supportedPrefixes.Contains(prefix) || !MatchesEvidenceBackedNumberedSeriesPrefix(entry.Value, prefix))
                        continue;
                    var canonical = CompactIdentity(prefix);
                    if (canonical.Length >= 6 && canonical.Length < entry.Key.WorkKey.Length)
                        aliases[entry.Key] = canonical;
                    break;
                }
            }
        }

        aliases.Seal();
        aliases.Boundaries.SealPairs();
        return aliases;
    }

    // Only independently observed, distinct #N episodes enter this common title boundary.
    // Entire whitespace-delimited words are required; never infer an arbitrary character prefix.
    private static string SharedNumberedProgrammePrefix(string firstWork, string secondWork)
    {
        var left = NormalizeCanonicalWhitespace(firstWork.Normalize(NormalizationForm.FormKC)).Trim();
        var right = NormalizeCanonicalWhitespace(secondWork.Normalize(NormalizationForm.FormKC)).Trim();
        var common = 0;
        while (common < Math.Min(left.Length, right.Length)
            && char.ToUpperInvariant(left[common]) == char.ToUpperInvariant(right[common]))
            common++;
        for (var end = common; end > 0;)
        {
            var boundary = left.LastIndexOf(' ', end - 1);
            if (boundary < 0) break;
            var prefix = left[..boundary].TrimEnd();
            if (MatchesEvidenceBackedNumberedSeriesPrefix(left, prefix)
                && MatchesEvidenceBackedNumberedSeriesPrefix(right, prefix))
                return prefix;
            end = boundary;
        }
        return string.Empty;
    }

    private static bool MatchesEvidenceBackedNumberedSeriesPrefix(string title, string prefix)
    {
        if (prefix.Length < 6 || prefix.Count(char.IsLetterOrDigit) < 6
            || !prefix.Any(char.IsLetter)
            || LooksLikeBroadcastContainerLabel(prefix)
            || title.Length <= prefix.Length + 1
            || !title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || title[prefix.Length] != ' ')
            return false;
        return title[(prefix.Length + 1)..].Count(char.IsLetterOrDigit) >= 8;
    }

    // 録画実績・復旧 — One scoring snapshot uses one observation of keyword-rule provenance and reservation
    // history. Never rebuild these indices separately for local continuity, base score and learned
    // preference: all projections must see the same matching source record.
    private readonly record struct AIrhythmScoringRuleIndices(
        IReadOnlyDictionary<int, TvAirKeywordRuleDto> EnabledById,
        IReadOnlyDictionary<int, TvAirKeywordRuleDto> SearchCastById);

    private static AIrhythmScoringRuleIndices BuildScoringRuleIndices(
        IReadOnlyList<TvAirKeywordRuleDto> rules)
    {
        var enabled = new Dictionary<int, TvAirKeywordRuleDto>();
        var searchCast = new Dictionary<int, TvAirKeywordRuleDto>();
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            // 推薦・学習 — The first enabled occurrence wins for base evidence; the first enabled SearchCast occurrence
            // independently wins for cast intent. Those can differ when duplicate rule IDs have different SearchCast
            // flags.
            enabled.TryAdd(rule.RuleId, rule);
            if (rule.SearchCast)
                searchCast.TryAdd(rule.RuleId, rule);
        }
        return new(enabled, searchCast);
    }

    private static Dictionary<string, TvAirReservationDto> BuildLatestReservationIndex(
        IReadOnlyList<TvAirReservationDto> records)
    {
        var index = new Dictionary<string, TvAirReservationDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var reservation in records)
        {
            if (string.IsNullOrWhiteSpace(reservation.ReservationId))
                continue;
            // 処理条件 — Strictly greater preserves the first row on equal timestamps, matching stable
            // OrderByDescending(...).First() within each case-insensitive group.
            if (!index.TryGetValue(reservation.ReservationId, out var current)
                || reservation.UpdatedAt > current.UpdatedAt)
                index[reservation.ReservationId] = reservation;
        }
        return index;
    }

    private readonly record struct AIrhythmLocalEvidenceState(
        IReadOnlyDictionary<string, AIrhythmLocalWorkAggregate> WorkAggregates,
        IReadOnlyDictionary<string, AIrhythmLocalContinuitySource[]> ContinuitySources);

    private static AIrhythmLocalEvidenceState BuildLocalEvidenceState(
        AIrhythmRuntimeSnapshot snapshot,
        AIrhythmEvidenceIdentityContext identityContext,
        IReadOnlyDictionary<int, TvAirKeywordRuleDto> rulesById,
        IReadOnlyDictionary<string, TvAirReservationDto> reservationById)
    {
        var aggregates = new Dictionary<string, AIrhythmLocalWorkAggregate>(StringComparer.OrdinalIgnoreCase);
        var continuitySources = new Dictionary<string, List<AIrhythmLocalContinuitySource>>(StringComparer.OrdinalIgnoreCase);
        var seenCausalWorkEvidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AIrhythmLocalWorkAggregate GetOrCreateAggregate(string key)
        {
            if (!aggregates.TryGetValue(key, out var aggregate))
            {
                aggregate = new AIrhythmLocalWorkAggregate();
                aggregates[key] = aggregate;
            }
            return aggregate;
        }

        void AddContinuitySource(AIrhythmLocalEpisodeIdentity identity, string sourceKind, DateTimeOffset sourceTime)
        {
            if (!continuitySources.TryGetValue(identity.WorkKey, out var list))
            {
                list = new List<AIrhythmLocalContinuitySource>();
                continuitySources[identity.WorkKey] = list;
            }
            list.Add(new AIrhythmLocalContinuitySource(identity, sourceKind, sourceTime));
        }

        void AddEvidence(
            string? title,
            AIrhythmServiceIdentity service,
            DateTimeOffset when,
            AIrhythmCanonicalEvidenceFacts canonicalFacts,
            bool isRecording,
            bool isAutomatedReservation,
            bool allowWorkEvidence,
            string causalKey,
            string sourceKind)
        {
            var hasEpisodeSource = TryBuildLocalEpisodeIdentityForContinuityCached(
                title,
                service,
                identityContext,
                out var sourceIdentity);
            var workKey = !canonicalFacts.UsesExternalCanonicalTitle
                    ? canonicalFacts.WorkKey
                    : CanonicalizeLocalWorkKey(
                        LocalWorkKeyCached(title, service, identityContext),
                        service,
                        identityContext.WorkAliases);

            if (!allowWorkEvidence || workKey.Length < 3)
                return;

            var firstCausalObservation = seenCausalWorkEvidence.Add(causalKey);
            if (firstCausalObservation)
            {
                var aggregate = GetOrCreateAggregate(workKey);
                if (isRecording)
                    aggregate.RecordingCount++;
                else
                {
                    aggregate.ReservationCount++;
                    if (!isAutomatedReservation)
                        aggregate.HasNonAutomatedReservation = true;
                }
                aggregate.AddActivity(when);
            }

            // Continuity keeps episode positions without creating more preference votes:
            // one originating automatic rule contributes only one work-activity fact.
            if (hasEpisodeSource)
                AddContinuitySource(sourceIdentity with { WorkKey = workKey }, sourceKind, when);
        }

        foreach (var item in snapshot.History)
        {
            if (!AIrhythmDataState.IsUsefulHistory(item))
                continue;
            var facts = CanonicalEvidenceFacts(item, identityContext);
            var sourceReservation = FindOriginatingReservation(item, reservationById);
            var axes = BehaviorEvidenceAxesForRecording(item, reservationById, rulesById);
            var automated = sourceReservation is not null
                ? sourceReservation.Intent is TvAirReservationIntent.AutomaticSearch or TvAirReservationIntent.KeywordRule
                : AIrhythmDataState.TryGetRecordedPreferenceOrigin(item, out var persistedIntent, out _)
                    && persistedIntent is TvAirReservationIntent.AutomaticSearch or TvAirReservationIntent.KeywordRule;
            var causalKey = AIrhythmDataState.RecordingEvidenceCausalIdentity(item);
            AddEvidence(
                item.ProgramTitle,
                facts.ServiceIdentity,
                item.ActualStart ?? item.Start,
                facts,
                isRecording: true,
                isAutomatedReservation: automated,
                allowWorkEvidence: axes.Work,
                causalKey: causalKey,
                sourceKind: automated ? "automated_recording" : "recording");
        }

        foreach (var item in snapshot.Reservations)
        {
            if (!AIrhythmDataState.IsUsefulReservation(item) || ReservationEvidenceWeight(item) <= 0)
                continue;
            var isAutomated = item.Intent is TvAirReservationIntent.AutomaticSearch or TvAirReservationIntent.KeywordRule;
            var facts = CanonicalEvidenceFacts(item, identityContext);
            var axes = BehaviorEvidenceAxesForReservation(item, rulesById);
            var causalKey = isAutomated
                ? $"{AIrhythmPreferenceOriginPolicy.AutomatedEvidenceCohort(item)}|work:{facts.WorkKey}"
                : AIrhythmDataState.ReservationEvidenceCausalIdentity(item);
            AddEvidence(
                item.ProgramTitle,
                facts.ServiceIdentity,
                item.Start,
                facts,
                isRecording: false,
                isAutomatedReservation: isAutomated,
                allowWorkEvidence: axes.Work,
                causalKey: causalKey,
                sourceKind: isAutomated ? "automated_reservation" : "reservation");
        }

        return new AIrhythmLocalEvidenceState(
            aggregates,
            continuitySources.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase));
    }

    private static AIrhythmLocalEvidenceStrength LowerLocalEvidenceStrength(AIrhythmLocalEvidenceStrength strength)
        => strength switch
        {
            AIrhythmLocalEvidenceStrength.Strong => AIrhythmLocalEvidenceStrength.Moderate,
            AIrhythmLocalEvidenceStrength.Moderate => AIrhythmLocalEvidenceStrength.Weak,
            AIrhythmLocalEvidenceStrength.Weak => AIrhythmLocalEvidenceStrength.None,
            _ => AIrhythmLocalEvidenceStrength.None
        };

    private static AIrhythmLocalEvidenceStrength ContinuityStrengthForDistance(int distance)
        => distance switch
        {
            1 => AIrhythmLocalEvidenceStrength.Strong,
            2 => AIrhythmLocalEvidenceStrength.Moderate,
            _ => AIrhythmLocalEvidenceStrength.None
        };

    private static AIrhythmLocalContinuityEvaluation EvaluateLocalContinuity(
        TvAirProgramEventDto candidate,
        IReadOnlyDictionary<string, int[]> numericLocalValuesByService,
        IReadOnlyDictionary<string, AIrhythmLocalContinuitySource[]> continuitySources,
        IReadOnlyDictionary<AIrhythmLocalWorkAliasKey, string> localWorkAliases,
        IReadOnlyDictionary<string, int[]> numericEvidenceValuesByService)
    {
        var replay = IsReplayTitle(candidate.Title);
        var service = ServiceIdentityOf(candidate);
        var hasIdentity = TryBuildLocalEpisodeIdentity(
            candidate.Title,
            service,
            localWorkAliases,
            numericEvidenceValuesByService,
            out var candidateIdentity);
        var workKey = hasIdentity
            ? candidateIdentity.WorkKey
            : CanonicalizeLocalWorkKey(
                LocalWorkKey(candidate.Title, service, numericLocalValuesByService),
                service,
                localWorkAliases);

        if (replay || !hasIdentity)
            return new(workKey, hasIdentity ? candidateIdentity.EpisodeNumber : 0, AIrhythmLocalEvidenceStrength.None, false, 0, replay, string.Empty);

        var bestStrength = AIrhythmLocalEvidenceStrength.None;
        var bestDifferentService = false;
        var bestDistance = 0;
        var bestSourceKind = string.Empty;

        if (continuitySources.TryGetValue(candidateIdentity.WorkKey, out var sources))
        {
            foreach (var source in sources)
            {
                if (source.Identity.IsReplay || source.SourceTime >= candidate.Start)
                    continue;

                var distance = candidateIdentity.EpisodeNumber - source.Identity.EpisodeNumber;
                var sourceStrength = ContinuityStrengthForDistance(distance);
                if (sourceStrength == AIrhythmLocalEvidenceStrength.None)
                    continue;

                var sameService = candidateIdentity.ServiceIdentity.IsValid
                    && source.Identity.ServiceIdentity.IsValid
                    && candidateIdentity.ServiceIdentity.Equals(source.Identity.ServiceIdentity);
                if (!sameService)
                    sourceStrength = LowerLocalEvidenceStrength(sourceStrength);
                if ((int)sourceStrength <= (int)bestStrength)
                    continue;

                bestStrength = sourceStrength;
                bestDifferentService = !sameService;
                bestDistance = distance;
                bestSourceKind = source.SourceKind;
            }
        }

        return new(workKey, candidateIdentity.EpisodeNumber, bestStrength, bestDifferentService, bestDistance, replay, bestSourceKind);
    }

    private static AIrhythmLocalContinuityEvaluation EvaluateLocalContinuityFromCanonicalFacts(
        TvAirProgramEventDto candidate,
        IReadOnlyDictionary<string, AIrhythmLocalContinuitySource[]> continuitySources,
        AIrhythmEvidenceIdentityContext identityContext,
        AIrhythmCanonicalEvidenceFacts facts)
    {
        // 外部情報 — External canonical-title substitution can intentionally differ from the local continuity
        // identity, so those candidates use the full continuity evaluation path.
        if (facts.UsesExternalCanonicalTitle)
        {
            return EvaluateLocalContinuity(
                candidate,
                identityContext.NumericLocalValuesByService,
                continuitySources,
                identityContext.WorkAliases,
                identityContext.NumericEvidenceValuesByService);
        }

        // 保存・読込 — Episode parsing is invariant for the same title + service inside one immutable snapshot. Cache
        // both positive and negative parse results so repeated EPG rows never rerun the same normalization /
        // regex pipeline. Continuity itself remains time-sensitive and is evaluated below for every candidate
        // against source timestamps.
        if (!TryBuildLocalEpisodeIdentityForContinuityCached(
                candidate.Title,
                facts.ServiceIdentity,
                identityContext,
                out var candidateIdentity))
        {
            return new(facts.WorkKey, 0, AIrhythmLocalEvidenceStrength.None, false, 0, facts.IsReplay, string.Empty);
        }

        candidateIdentity = candidateIdentity with { WorkKey = facts.WorkKey };
        if (facts.IsReplay)
            return new(candidateIdentity.WorkKey, candidateIdentity.EpisodeNumber, AIrhythmLocalEvidenceStrength.None, false, 0, true, string.Empty);

        var bestStrength = AIrhythmLocalEvidenceStrength.None;
        var bestDifferentService = false;
        var bestDistance = 0;
        var bestSourceKind = string.Empty;

        if (continuitySources.TryGetValue(candidateIdentity.WorkKey, out var sources))
        {
            foreach (var source in sources)
            {
                if (source.Identity.IsReplay || source.SourceTime >= candidate.Start)
                    continue;

                var distance = candidateIdentity.EpisodeNumber - source.Identity.EpisodeNumber;
                var sourceStrength = ContinuityStrengthForDistance(distance);
                if (sourceStrength == AIrhythmLocalEvidenceStrength.None)
                    continue;

                var sameService = candidateIdentity.ServiceIdentity.IsValid
                    && source.Identity.ServiceIdentity.IsValid
                    && candidateIdentity.ServiceIdentity.Equals(source.Identity.ServiceIdentity);
                if (!sameService)
                    sourceStrength = LowerLocalEvidenceStrength(sourceStrength);
                if ((int)sourceStrength <= (int)bestStrength)
                    continue;

                bestStrength = sourceStrength;
                bestDifferentService = !sameService;
                bestDistance = distance;
                bestSourceKind = source.SourceKind;
            }
        }

        return new(candidateIdentity.WorkKey, candidateIdentity.EpisodeNumber, bestStrength, bestDifferentService, bestDistance, false, bestSourceKind);
    }

    private static double LocalContinuityAdjustmentValue(AIrhythmLocalEvidenceStrength strength)
        => strength switch
        {
            AIrhythmLocalEvidenceStrength.Strong => 0.50d,
            AIrhythmLocalEvidenceStrength.Moderate => 0.25d,
            _ => 0.0d
        };

    private static double LocalInterestAdjustmentValue(AIrhythmLocalEvidenceStrength strength)
        => strength switch
        {
            AIrhythmLocalEvidenceStrength.Strong => 0.25d,
            AIrhythmLocalEvidenceStrength.Moderate => 0.125d,
            // 録画実績・復旧 — Weak means only one useful recording/reservation occurrence. Retain it as evidence, but a
            // single occurrence does not move the product ranking.
            _ => 0.0d
        };

    private static AIrhythmLocalEvidenceStrength EvaluateInterestStrength(AIrhythmLocalWorkAggregate? aggregate)
    {
        if (aggregate is null || aggregate.RecordingCount + aggregate.ReservationCount <= 0)
            return AIrhythmLocalEvidenceStrength.None;

        var activeDays = aggregate.ActiveDays.Count;
        var activeWeeks = aggregate.ActiveWeeks.Count;
        AIrhythmLocalEvidenceStrength strength;
        if (activeWeeks >= 3
            || (activeWeeks >= 2 && aggregate.RecordingCount > 0 && aggregate.ReservationCount > 0))
            strength = AIrhythmLocalEvidenceStrength.Strong;
        else if (activeDays >= 2
            || activeWeeks >= 2)
            strength = AIrhythmLocalEvidenceStrength.Moderate;
        else
            strength = AIrhythmLocalEvidenceStrength.Weak;

        return strength;
    }

    private static AIrhythmLocalEvidenceFamily DominantLocalEvidenceFamily(
        AIrhythmLocalEvidenceStrength continuity,
        AIrhythmLocalEvidenceStrength interest)
    {
        if (continuity != AIrhythmLocalEvidenceStrength.None
            && (int)continuity >= (int)interest)
            return AIrhythmLocalEvidenceFamily.ContinuityFamily;
        if (interest != AIrhythmLocalEvidenceStrength.None)
            return AIrhythmLocalEvidenceFamily.ExplicitInterestFamily;
        return AIrhythmLocalEvidenceFamily.None;
    }

    private static double LocalEvidenceAdjustmentValue(
        AIrhythmLocalEvidenceStrength continuity,
        AIrhythmLocalEvidenceStrength interest,
        out AIrhythmLocalEvidenceFamily dominantFamily)
    {
        dominantFamily = DominantLocalEvidenceFamily(continuity, interest);
        return dominantFamily switch
        {
            AIrhythmLocalEvidenceFamily.ContinuityFamily => LocalContinuityAdjustmentValue(continuity),
            AIrhythmLocalEvidenceFamily.ExplicitInterestFamily => LocalInterestAdjustmentValue(interest),
            _ => 0.0d
        };
    }

    private static AIrhythmLocalEvidenceShadowRow EvaluateLocalEvidenceShadow(
        TvAirProgramEventDto candidate,
        AIrhythmLocalContinuityEvaluation continuityEvaluation,
        IReadOnlyDictionary<string, AIrhythmLocalWorkAggregate> aggregates,
        DateTimeOffset now)
    {
        var workKey = continuityEvaluation.WorkKey;
        aggregates.TryGetValue(workKey, out var aggregate);
        var interest = EvaluateInterestStrength(aggregate);
        var continuity = continuityEvaluation.Strength;

        var localAdjustmentValue = LocalEvidenceAdjustmentValue(continuity, interest, out var dominantFamily);
        var proposedAdjustment = dominantFamily switch
        {
            AIrhythmLocalEvidenceFamily.ContinuityFamily => $"continuity:{localAdjustmentValue:0.00}",
            AIrhythmLocalEvidenceFamily.ExplicitInterestFamily => $"interest:{localAdjustmentValue:0.000}",
            _ => "none"
        };

        var lastSeenDays = aggregate?.LastSeen is DateTimeOffset lastSeen
            ? Math.Max(0, (int)Math.Floor((now - lastSeen).TotalDays))
            : -1;

        return new(
            $"{candidate.NetworkId}:{candidate.TransportStreamId}:{candidate.ServiceId}:{candidate.EventNumber}:{candidate.Start.UtcDateTime.Ticks}",
            workKey,
            continuityEvaluation.EpisodeNumber,
            continuity,
            aggregate?.RecordingCount ?? 0,
            aggregate?.ReservationCount ?? 0,
            aggregate?.ActiveDays.Count ?? 0,
            aggregate?.ActiveWeeks.Count ?? 0,
            lastSeenDays,
            interest,
            dominantFamily,
            proposedAdjustment,
            continuityEvaluation.DifferentService,
            continuityEvaluation.EpisodeDistance,
            continuityEvaluation.Replay,
            continuityEvaluation.SourceKind);
    }

    internal static void InvalidateScoreResultCache(bool keepTermMatches = false)
    {
        lock (ScoreResultCacheGate)
        {
            if (!keepTermMatches) PreviousTermMatches = null;
            CachedScoreSnapshot = null;
            CachedScoreExternalEvidenceGeneration = -1;
            CachedScoreIdentityFingerprint = string.Empty;
            CachedScoreInterestFingerprint = string.Empty;
            CachedScoreRecommendations = null;
            CachedCalibrationCandidates = new();
        }
    }

    internal static bool TryStagePreChoiceCalibrationCandidate(int networkId, int transportStreamId, int serviceId, int eventNumber, DateTimeOffset start)
    {
        lock (ScoreResultCacheGate)
        {
            var now = DateTimeOffset.Now;
            foreach (var stale in PendingPreChoiceCalibrationCandidates
                         .Where(x => now - x.Value.CapturedAt > PendingPreChoiceCalibrationLifetime)
                         .Select(x => x.Key)
                         .ToArray())
                PendingPreChoiceCalibrationCandidates.Remove(stale);

            var scored = CachedScoreRecommendations;
            if (scored is null)
                return false;

            foreach (var recommendation in scored)
            {
                var identity = recommendation.EventIdentity;
                if (identity is null
                    || identity.NetworkId != networkId
                    || identity.TransportStreamId != transportStreamId
                    || identity.ServiceId != serviceId
                    || identity.EventNumber != eventNumber || identity.Start != start)
                    continue;

                var key = CalibrationEventKey(networkId, transportStreamId, serviceId, eventNumber, identity.Start);
                if (!CachedCalibrationCandidates.TryGetValue(key, out var candidate))
                    return false;

                PendingPreChoiceCalibrationCandidates[key] = (candidate, now);
                return true;
            }
            return false;
        }
    }

    internal static bool TryGetPreChoiceCalibrationCandidate(TvAirReservationDto reservation, out AIrhythmEvidenceCalibrationCandidate candidate)
    {
        candidate = default;
        var key = CalibrationEventKey(reservation.NetworkId, reservation.TransportStreamId, reservation.ServiceId, reservation.EventNumber, reservation.Start);
        lock (ScoreResultCacheGate)
        {
            var now = DateTimeOffset.Now;
            foreach (var stale in PendingPreChoiceCalibrationCandidates
                         .Where(x => now - x.Value.CapturedAt > PendingPreChoiceCalibrationLifetime)
                         .Select(x => x.Key)
                         .ToArray())
                PendingPreChoiceCalibrationCandidates.Remove(stale);

            if (PendingPreChoiceCalibrationCandidates.Remove(key, out var staged)
                && now - staged.CapturedAt <= PendingPreChoiceCalibrationLifetime)
            {
                candidate = staged.Candidate;
                return true;
            }
            return CachedCalibrationCandidates.TryGetValue(key, out candidate);
        }
    }

    private static AIrhythmCalibrationEventKey CalibrationEventKey(int networkId, int transportStreamId, int serviceId, int eventNumber, DateTimeOffset start)
        => new(networkId, transportStreamId, serviceId, eventNumber, start.UtcDateTime.Ticks);

    private readonly record struct AIrhythmReservedWorkKey(string WorkKey, AIrhythmServiceIdentity ServiceIdentity)
    {
        public bool Equals(AIrhythmReservedWorkKey other)
            => ServiceIdentity.Equals(other.ServiceIdentity)
                && string.Equals(WorkKey, other.WorkKey, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(WorkKey ?? string.Empty), ServiceIdentity);
    }

}
