namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    private static bool TryReadUsageCounterState(ITvAirPluginRuntimeContext context, out AIrhythmUsageCounterState? stored)
    {
        stored = null;
        try
        {
            var result = context.Storage.Get("usage", "totals");
            if (!result.Succeeded)
                return !context.Storage.Exists("usage", "totals");
            var json = result.Value?.Value?.ToString();
            if (string.IsNullOrWhiteSpace(json))
                return !context.Storage.Exists("usage", "totals");
            stored = JsonSerializer.Deserialize<AIrhythmUsageCounterState>(json, JsonOptions);
            return stored is not null && (stored.Version == 1
                || (stored.Version is 2 or 3 or 4) && stored.RecordingAccountingStart is not null
                    && stored.CountedRecordingKeys is not null
                    && stored.CountedRecordingKeys.All(x => x.Length == 64 && x.All(Uri.IsHexDigit)));
        }
        catch { return false; }
    }

    private static void PersistUsageCounterState(ITvAirPluginRuntimeContext context)
    {
        // 録画実績・復旧 — Concurrent recording/reservation notifications must not persist an older snapshot after a
        // newer total. The serialized writer always reads the latest in-memory totals, and verification failure
        // leaves a retry marker.
        lock (UsageTotalsPersistenceGate)
        {
            AIrhythmUsageTotals totals;
            DateTimeOffset accountingStart;
            string[] receiptKeys;
            long receiptRevision;
            lock (Gate)
            {
                if (!ReferenceEquals(_runtimeContext, context) || !_usageTotalsInitialized)
                    return;
                totals = _usageTotals;
                accountingStart = _usageRecordingAccountingStart;
                receiptRevision = _usageRecordingLedgerRevision;
                receiptKeys = UsageCountedRecordingKeys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
            try
            {
                var json = JsonSerializer.Serialize(new AIrhythmUsageCounterState(
                    totals.RecordingTotal, Version: 4, RecordingAccountingStart: accountingStart,
                    CountedRecordingKeys: receiptKeys), JsonOptions);
                var written = context.Storage.Set("usage", "totals", json, expectedRevision: null);
                if (!written.Succeeded)
                    throw new InvalidOperationException("Usage totals write failed");
                var readback = context.Storage.Get("usage", "totals");
                if (!readback.Succeeded || !string.Equals(readback.Value?.Value?.ToString(), json, StringComparison.Ordinal))
                    throw new InvalidOperationException("Usage totals verification failed");
                lock (Gate) _usageTotalsDirty = _usageTotals.RecordingTotal != totals.RecordingTotal
                    || _usageRecordingLedgerRevision != receiptRevision;
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                lock (Gate) _usageTotalsDirty = true;
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"usage totals persistence deferred type={ex.GetType().Name} action=retry_on_read");
                #endif
            }
        }
    }

    // 録画実績・復旧 — A Host ID and numeric service tuple alone cannot always distinguish historic
    // broadcasts: some imported rows carry the same numeric tuple despite different station names.
    // Bind the immutable broadcast occurrence to a normalized station, without using mutable programme
    // titles, recording end times, EPG descriptions, or a particular title-specific exception.
    private static string LegacyRecordingIdentity(
        string? recordingId, string? reservationId,
        int networkId, int transportStreamId, int serviceId, int eventId,
        DateTimeOffset scheduledStart, DateTimeOffset start)
    {
        var broadcastStart = scheduledStart == default ? start : scheduledStart;
        var scope = $"recording:v2:{networkId}:{transportStreamId}:{serviceId}:{broadcastStart.UtcDateTime.Ticks}";
        var recording = recordingId?.Trim() ?? string.Empty;
        if (recording.Length != 0)
            return $"{scope}:id:{recording.Length}:{recording}";
        var reservation = reservationId?.Trim() ?? string.Empty;
        if (reservation.Length != 0)
            return $"{scope}:reservation:{reservation.Length}:{reservation}";
        return $"{scope}:event:{eventId}:{start.UtcDateTime.Ticks}";
    }

    private static readonly AIrhythmTitleTransformCache<string, string> StationDigests = new();

    private static string RecordingStationFingerprint(string? serviceName)
        => StationDigests.GetOrAdd(serviceName ?? string.Empty, serviceName?.Length ?? 0, ComputeStationFingerprint);

    private static string ComputeStationFingerprint(string serviceName)
    {
        // Station spelling variations (full-width Latin digits/space) resolve to the same value.
        // All projections use this one function. The digest does not expose programme metadata.
        var normalized = new string((serviceName ?? string.Empty).Normalize(NormalizationForm.FormKC)
            .Where(c => !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant).ToArray());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
    }

    private static string RecordingIdentity(
        string? recordingId, string? reservationId,
        int networkId, int transportStreamId, int serviceId, int eventId,
        DateTimeOffset scheduledStart, DateTimeOffset start, string? serviceName)
    {
        var legacy = LegacyRecordingIdentity(recordingId, reservationId,
            networkId, transportStreamId, serviceId, eventId, scheduledStart, start);
        return "recording:v3:" + legacy["recording:v2:".Length..]
            + ":station:" + RecordingStationFingerprint(serviceName);
    }

    private static string LegacyUsageRecordingIdentity(TvAirRecordingHistoryDto item)
        => LegacyRecordingIdentity(item.RecordingId, item.ReservationId,
            item.NetworkId, item.TransportStreamId, item.ServiceId, item.EventId,
            item.ScheduledStartTime, item.Start);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TvAirRecordingHistoryDto, string> RecordingKeys = new();
    private static string UsageRecordingIdentity(TvAirRecordingHistoryDto item)
        => RecordingKeys.GetValue(item, static row => ComputeRecordingKey(row));

    private static string ComputeRecordingKey(TvAirRecordingHistoryDto item)
        => RecordingIdentity(item.RecordingId, item.ReservationId,
            item.NetworkId, item.TransportStreamId, item.ServiceId, item.EventId,
            item.ScheduledStartTime, item.Start, item.ServiceName);

    // A broadcast occurrence is independent of booking operations, event renumbering and recording attempts.
    // Prefer the scheduled start over the actual/adjusted start; a later broadcast has its own identity.
    private static string ReservationAiringIdentity(int networkId, int transportStreamId, int serviceId,
        DateTimeOffset scheduledStart, string? serviceName)
    {
        if (!new AIrhythmServiceIdentity(networkId, transportStreamId, serviceId).IsValid
            || scheduledStart == default || string.IsNullOrWhiteSpace(serviceName))
            return string.Empty;
        return $"reservation:airing:v1:{networkId}:{transportStreamId}:{serviceId}:{scheduledStart.UtcDateTime.Ticks}:station:{RecordingStationFingerprint(serviceName)}";
    }

    // The booking identity uses its original creation, not its mutable EPG schedule.
    // A slot-scoped key is retained only for older facts without verified creation provenance.
    private static string BookingLearningIdentity(string? reservationId, int networkId, int transportStreamId,
        int serviceId, string? serviceName, DateTimeOffset scheduledStart, DateTimeOffset? createdAt = null)
    {
        if (string.IsNullOrWhiteSpace(reservationId) || string.IsNullOrWhiteSpace(serviceName)
            || !new AIrhythmServiceIdentity(networkId, transportStreamId, serviceId).IsValid) return string.Empty;
        var encodedId = Convert.ToHexString(Encoding.UTF8.GetBytes(reservationId.Trim().ToUpperInvariant()));
        if (createdAt is { } created && created != default)
            return $"reservation:booking:v2:{encodedId}:{created.UtcDateTime.Ticks}:{networkId}:{transportStreamId}:{serviceId}:{RecordingStationFingerprint(serviceName)}";
        var airing = ReservationAiringIdentity(networkId, transportStreamId, serviceId, scheduledStart, serviceName);
        return airing.Length == 0 ? string.Empty : $"reservation:booking:v1:{encodedId}:{airing}";
    }

    internal static string ReservationLearningIdentity(TvAirReservationDto item)
        => BookingLearningIdentity(item.ReservationId, item.NetworkId, item.TransportStreamId, item.ServiceId,
            item.ServiceName, item.ScheduledStart ?? item.Start, item.CreatedAt);

    private static string ReservationSlotBookingIdentity(TvAirReservationDto item)
        => BookingLearningIdentity(item.ReservationId, item.NetworkId, item.TransportStreamId, item.ServiceId,
            item.ServiceName, item.ScheduledStart ?? item.Start);

    private static string ReservationEvidenceCausalIdentityCore(TvAirReservationDto item)
        => ReservationAiringIdentity(item.NetworkId, item.TransportStreamId, item.ServiceId,
            item.ScheduledStart ?? item.Start, item.ServiceName);

    private static string RecordingSlotBookingIdentity(TvAirRecordingHistoryDto item, DateTimeOffset? createdAt = null)
        => BookingLearningIdentity(item.ReservationId, item.NetworkId, item.TransportStreamId, item.ServiceId,
            item.ServiceName, item.ScheduledStartTime == default ? item.Start : item.ScheduledStartTime, createdAt);

    internal static string RecordingBackedBookingIdentity(TvAirRecordingHistoryDto item)
        => BookingFor(item).Key;

    internal static string LegacyReservationLearningIdentity(TvAirReservationDto item)
        => string.IsNullOrWhiteSpace(item.ReservationId) ? string.Empty : $"reservation:{item.ReservationId}";

    internal static string RecordingEvidenceCausalIdentity(TvAirRecordingHistoryDto item)
    {
        var occurrence = string.IsNullOrWhiteSpace(item.ReservationId) ? string.Empty
            : ReservationAiringIdentity(item.NetworkId, item.TransportStreamId, item.ServiceId,
                item.ScheduledStartTime == default ? item.Start : item.ScheduledStartTime, item.ServiceName);
        return occurrence.Length > 0 ? occurrence : UsageRecordingIdentity(item);
    }

    internal static string ReservationEvidenceCausalIdentity(TvAirReservationDto item)
    {
        var occurrence = ReservationEvidenceCausalIdentityCore(item);
        return occurrence.Length > 0 ? occurrence : RecordingIdentity(null, item.ReservationId, item.NetworkId,
            item.TransportStreamId, item.ServiceId, item.EventNumber,
            item.ScheduledStart ?? item.Start, item.Start, item.ServiceName);
    }

    internal static bool RecordingBelongsToReservationOccurrence(
        TvAirRecordingHistoryDto recording, TvAirReservationDto reservation)
    {
        if (string.IsNullOrWhiteSpace(recording.ReservationId)
            || !string.Equals(recording.ReservationId, reservation.ReservationId, StringComparison.OrdinalIgnoreCase)
            || recording.NetworkId != reservation.NetworkId || recording.TransportStreamId != reservation.TransportStreamId
            || recording.ServiceId != reservation.ServiceId
            || RecordingStationFingerprint(recording.ServiceName) != RecordingStationFingerprint(reservation.ServiceName)
            || (reservation.CreatedAt != default && reservation.CreatedAt > (recording.ActualStart ?? recording.Start)))
            return false;
        var recordedStart = recording.ScheduledStartTime == default ? recording.Start : recording.ScheduledStartTime;
        if (recordedStart == (reservation.ScheduledStart ?? reservation.Start)) return true;
        // A shifted schedule can still be the same recording. Require exact Host recording
        // timestamps or the same event with overlapping broadcast intervals. ID alone is never proof.
        if (!recording.ResultFinalized || reservation.CreatedAt == default) return false;
        if (recording.ActualStart is { } started && reservation.RecordingStartedAt == started) return true;
        if (recording.ActualEnd is { } ended && reservation.RecordingFinishedAt == ended) return true;
        return recording.EventId > 0 && recording.EventId == reservation.EventNumber
            && recordedStart < reservation.End && reservation.Start < recording.End;
    }

    private static TvAirReservationDto? FindVerifiedRecordingOrigin(TvAirRecordingHistoryDto recording,
        IEnumerable<TvAirReservationDto> candidates, DateTimeOffset? knownCreation = null)
    {
        var matching = candidates.Where(IsExistingReservation)
            .Where(x => knownCreation is null || x.CreatedAt == knownCreation)
            .Where(x => RecordingBelongsToReservationOccurrence(recording, x))
            .GroupBy(ReservationLearningIdentity, StringComparer.Ordinal).Take(2).ToArray();
        return matching.Length == 1 && matching[0].Key.Length > 0 ? matching[0].First() : null;
    }

    private static string CanonicalRecordingFactIdentity(AIrhythmRecordingFact fact)
        => RecordingIdentity(fact.RecordingId, fact.ReservationId,
            fact.NetworkId, fact.TransportStreamId, fact.ServiceId, fact.EventId,
            fact.ScheduledStartTime, fact.Start, fact.ServiceName);

    private static string LegacyRecordingFactIdentity(AIrhythmRecordingFact fact)
        => LegacyRecordingIdentity(fact.RecordingId, fact.ReservationId,
            fact.NetworkId, fact.TransportStreamId, fact.ServiceId, fact.EventId,
            fact.ScheduledStartTime, fact.Start);

    // 録画実績・復旧 — Read-only bridge for historical recovery journals. Existing journal rows are never discarded
    // just because their IDs predate the scoped identity.
    private static string LegacyRecoveryIdentity(TvAirRecordingHistoryDto item)
    {
        if (!string.IsNullOrWhiteSpace(item.RecordingId))
            return item.RecordingId.Trim();
        if (!string.IsNullOrWhiteSpace(item.ReservationId))
            return $"reservation:{item.ReservationId.Trim()}:{item.Start.UtcDateTime.Ticks}:{item.End.UtcDateTime.Ticks}";
        return $"recording:{item.NetworkId}:{item.TransportStreamId}:{item.ServiceId}:{item.EventId}:{item.Start.UtcDateTime.Ticks}:{item.End.UtcDateTime.Ticks}";
    }

    private static bool IsSameLegacyRecoveryAttempt(AIrhythmRecoveryAttempt old, TvAirRecordingHistoryDto current)
        => string.Equals(old.Identity, LegacyRecoveryIdentity(current), StringComparison.OrdinalIgnoreCase)
            && old.NetworkId == current.NetworkId
            && old.TransportStreamId == current.TransportStreamId
            && old.ServiceId == current.ServiceId
            && old.ScheduledStartTime == current.ScheduledStartTime
            && old.Start == current.Start;

    // 録画実績・復旧 — Legacy recovery rows hold no separate RecordingId field. For a full fallback load, derive
    // the new key from their original identity and slot. Retain all distinct attempts even when old Host IDs
    // collide across months.
    private static string CanonicalRecoveryAttemptIdentity(AIrhythmRecoveryAttempt row)
    {
        if (row.Identity.StartsWith("recording:v3:", StringComparison.OrdinalIgnoreCase))
            return row.Identity;
        if (row.Identity.StartsWith("recording:v2:", StringComparison.OrdinalIgnoreCase))
            return "recording:v3:" + row.Identity["recording:v2:".Length..]
                + ":station:" + RecordingStationFingerprint(row.ServiceName);
        if (row.Identity.StartsWith("recording:", StringComparison.OrdinalIgnoreCase))
            return RecordingIdentity(null, null, row.NetworkId, row.TransportStreamId,
                row.ServiceId, row.EventId, row.ScheduledStartTime, row.Start, row.ServiceName);
        if (row.Identity.StartsWith("reservation:", StringComparison.OrdinalIgnoreCase))
        {
            var endSeparator = row.Identity.LastIndexOf(':');
            var beginSeparator = endSeparator <= 0 ? -1 : row.Identity.LastIndexOf(':', endSeparator - 1);
            var id = beginSeparator > "reservation:".Length
                ? row.Identity["reservation:".Length..beginSeparator]
                : row.Identity["reservation:".Length..];
            return RecordingIdentity(null, id, row.NetworkId, row.TransportStreamId,
                row.ServiceId, row.EventId, row.ScheduledStartTime, row.Start, row.ServiceName);
        }
        return RecordingIdentity(row.Identity, null, row.NetworkId, row.TransportStreamId,
            row.ServiceId, row.EventId, row.ScheduledStartTime, row.Start, row.ServiceName);
    }

    // Legacy journals may be indexed without migrating their canonical month. Verify the actual
    // historical row before suppressing the equivalent station-qualified attempt.
    private static bool IsSameRecoveryObservation(AIrhythmRecoveryAttempt old, TvAirRecordingHistoryDto current)
        => string.Equals(CanonicalRecoveryAttemptIdentity(old), UsageRecordingIdentity(current), StringComparison.OrdinalIgnoreCase)
            && string.Equals(old.ProgramTitle.Trim(), current.ProgramTitle.Trim(), StringComparison.Ordinal)
            && old.ScheduledStartTime == current.ScheduledStartTime
            && old.Start == current.Start;

    private static IReadOnlyList<TvAirRecordingHistoryDto> ReadRecordingHistory(
        ITvAirPluginRuntimeContext context, int limit)
    {
        IReadOnlyList<TvAirRecordingHistoryDto> Read(bool includeDetails)
            => context.Recordings.ListHistory(new TvAirRecordingHistoryQueryDto
            {
                IncludeSystemEntries = false,
                IncludeProgramDetails = includeDetails,
                Limit = limit
            });

        try { return Read(true); }
        catch (UnauthorizedAccessException) { return Read(false); }
    }

    private static AIrhythmRecordingFact ToRecordingFact(
        TvAirRecordingHistoryDto item, TvAirReservationDto? matchingReservation = null)
        => new(
            UsageRecordingIdentity(item),
            item.ReservationId ?? string.Empty,
            item.RecordingId ?? string.Empty,
            item.ServiceName ?? string.Empty,
            item.ProgramTitle ?? string.Empty,
            item.NetworkId, item.TransportStreamId, item.ServiceId, item.EventId,
            item.ScheduledStartTime,
            item.Genre ?? string.Empty,
            item.GenreCodes ?? string.Empty,
            item.Start, item.End, item.ActualStart, item.ActualEnd,
            item.Result ?? string.Empty,
            item.EndReason ?? string.Empty,
            item.FileCreated,
            item.ResultFinalized,
            item.DropCount, item.ErrorCount, item.ScrambleCount,
            item.QualityDataAvailable, item.QualityCompleteness ?? string.Empty,
            item.QualitySource ?? string.Empty,
            matchingReservation is not null || AIrhythmDataState.IsRecoveryReservation(item),
            matchingReservation?.Intent ?? TvAirReservationIntent.Unspecified,
            AIrhythmPreferenceOriginPolicy.RecordingSource(item, matchingReservation),
            item.Succeeded, item.TargetServiceScrambleCount,
            matchingReservation is { CreatedAt: var created } && created != default ? created : null,
            item.Summary, item.Detail, item.ExtendedItems);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIrhythmRecordingFact, TvAirRecordingHistoryDto> FactViews = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TvAirRecordingHistoryDto, ArchivedProgramme> Archives = new();

    internal static ArchivedProgramme? ArchiveOf(TvAirRecordingHistoryDto row)
        => Archives.TryGetValue(row, out var archive) ? archive : null;

    private static TvAirRecordingHistoryDto FromRecordingFact(AIrhythmRecordingFact fact)
        => FactViews.GetValue(fact, static value =>
        {
            var row = ProjectRecording(value);
            if (value.Archive is { } archive) Archives.Add(row, archive);
            return row;
        });

    private static TvAirRecordingHistoryDto ProjectRecording(AIrhythmRecordingFact fact)
        => new()
        {
            ReservationId = fact.ReservationId,
            RecordingId = fact.RecordingId,
            ServiceName = fact.ServiceName,
            ProgramTitle = fact.ProgramTitle,
            Summary = fact.Summary, Detail = fact.Detail, ExtendedItems = fact.ExtendedItems,
            NetworkId = fact.NetworkId,
            TransportStreamId = fact.TransportStreamId,
            ServiceId = fact.ServiceId,
            EventId = fact.EventId,
            ScheduledStartTime = fact.ScheduledStartTime,
            Genre = fact.Genre,
            GenreCodes = fact.GenreCodes,
            Start = fact.Start,
            End = fact.End,
            ActualStart = fact.ActualStart,
            ActualEnd = fact.ActualEnd,
            Result = fact.Result,
            EndReason = fact.EndReason,
            FileCreated = fact.FileCreated,
            ResultFinalized = fact.ResultFinalized && (fact.Succeeded.HasValue
                || AIrhythmRecoveryEvidencePolicy.HasConcreteLegacyRecoveryEvidence(fact.Result,
                    fact.EndReason, fact.FileCreated, fact.QualityDataAvailable,
                    fact.DropCount, fact.ErrorCount, fact.TargetServiceScrambleCount)),
            DropCount = fact.DropCount,
            ErrorCount = fact.ErrorCount,
            ScrambleCount = fact.ScrambleCount,
            TargetServiceScrambleCount = fact.TargetServiceScrambleCount,
            QualityDataAvailable = fact.QualityDataAvailable,
            QualityCompleteness = fact.QualityCompleteness,
            QualitySource = fact.QualitySource,
            // Historical rows lacked the typed flag. Their success is never inferred from missing data.
            Succeeded = fact.Succeeded ?? AIrhythmRecoveryEvidencePolicy.IsSuccessfulRecordingResult(fact.Result)
        };

    // 録画実績・復旧 — A finalized recording fact represents the original broadcast. A subsequent Host history row
    // with a matching scoped key is not sufficient to rewrite programme metadata when title or event
    // evidence conflicts; leave the persisted fact unchanged.
    private static bool HasRecordingFactMetadataConflict(AIrhythmRecordingFact saved, AIrhythmRecordingFact incoming)
        => (saved.ReservationCreatedAt is { } savedCreated && incoming.ReservationCreatedAt is { } incomingCreated
            && savedCreated != incomingCreated)
            || (!string.IsNullOrWhiteSpace(saved.ServiceName)
            && !string.IsNullOrWhiteSpace(incoming.ServiceName)
            && RecordingStationFingerprint(saved.ServiceName) != RecordingStationFingerprint(incoming.ServiceName))
            || (!string.IsNullOrWhiteSpace(saved.ProgramTitle)
                && !string.IsNullOrWhiteSpace(incoming.ProgramTitle)
                && !string.Equals(saved.ProgramTitle.Trim(), incoming.ProgramTitle.Trim(), StringComparison.Ordinal))
            || (saved.EventId != 0 && incoming.EventId != 0 && saved.EventId != incoming.EventId)
            || (!string.IsNullOrWhiteSpace(saved.ReservationId)
                && !string.IsNullOrWhiteSpace(incoming.ReservationId)
                && !string.Equals(saved.ReservationId.Trim(), incoming.ReservationId.Trim(), StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(saved.RecordingId)
                && !string.IsNullOrWhiteSpace(incoming.RecordingId)
                && !string.Equals(saved.RecordingId.Trim(), incoming.RecordingId.Trim(), StringComparison.OrdinalIgnoreCase))
            || (saved.ScheduledStartTime != default && incoming.ScheduledStartTime != default
                && saved.ScheduledStartTime != incoming.ScheduledStartTime)
            || (saved.Start != default && incoming.Start != default && saved.Start != incoming.Start);

    // 録画実績・復旧 — Snapshot refresh and finalization ingestion share one additive recording-fact merge.
    // Previously established metadata remains authoritative unless independent confirming evidence permits
    // correction; append missing quality once without changing unrelated histories or learner data.
    private static AIrhythmRecordingFact MergeRecordingFactMetadata(
        AIrhythmRecordingFact saved, AIrhythmRecordingFact incoming)
    {
        var savedQuality = FromRecordingFact(saved);
        var incomingQuality = ProjectRecording(incoming);
        // The same terminal-evidence policy owns persisted facts and the recovery journal.
        // A partial later success must not silently erase an earlier finalized failure.
        var terminalCorrection = AIrhythmRecoveryEvidencePolicy.IsVerifiedClean(incomingQuality)
            || AIrhythmRecoveryEvidencePolicy.IsDefective(incomingQuality);
        var adoptQuality = incoming.QualityDataAvailable
            && (AIrhythmRecoveryEvidencePolicy.HasVerifiedCompleteQuality(incomingQuality)
                || !saved.QualityDataAvailable
                || (!AIrhythmRecoveryEvidencePolicy.HasAbnormalQuality(savedQuality)
                    && AIrhythmRecoveryEvidencePolicy.HasAbnormalQuality(incomingQuality)));
        return saved with
        {
            ServiceName = string.IsNullOrWhiteSpace(saved.ServiceName) ? incoming.ServiceName : saved.ServiceName,
            ProgramTitle = string.IsNullOrWhiteSpace(saved.ProgramTitle) ? incoming.ProgramTitle : saved.ProgramTitle,
            Summary = saved.Archive?.HasSummary == true ? null : saved.Summary ?? incoming.Summary,
            Detail = saved.Archive?.HasDetail == true ? null : saved.Detail ?? incoming.Detail,
            ExtendedItems = saved.Archive?.HasExtended == true ? null : saved.ExtendedItems ?? incoming.ExtendedItems,
            EventId = saved.EventId == 0 ? incoming.EventId : saved.EventId,
            Genre = string.IsNullOrWhiteSpace(saved.Genre) ? incoming.Genre : saved.Genre,
            GenreCodes = string.IsNullOrWhiteSpace(saved.GenreCodes) ? incoming.GenreCodes : saved.GenreCodes,
            ActualEnd = saved.ActualEnd ?? incoming.ActualEnd,
            // New finalized information supersedes an incomplete earlier projection only for this
            // exact recording occurrence. Never overwrite a different programme's metadata.
            Result = terminalCorrection && !string.IsNullOrWhiteSpace(incoming.Result)
                ? incoming.Result : saved.Result,
            EndReason = terminalCorrection && !string.IsNullOrWhiteSpace(incoming.EndReason)
                ? incoming.EndReason : saved.EndReason,
            FileCreated = terminalCorrection && incoming.FileCreated.HasValue
                ? incoming.FileCreated : saved.FileCreated,
            ResultFinalized = saved.ResultFinalized || incoming.ResultFinalized,
            DropCount = adoptQuality ? incoming.DropCount : saved.DropCount,
            ErrorCount = adoptQuality ? incoming.ErrorCount : saved.ErrorCount,
            ScrambleCount = adoptQuality ? incoming.ScrambleCount : saved.ScrambleCount,
            // Independent nullable output-ES measurement must not erase existing quality
            // counters if the Host has not marked the overall quality packet complete.
            TargetServiceScrambleCount = incoming.TargetServiceScrambleCount
                ?? saved.TargetServiceScrambleCount,
            QualityDataAvailable = saved.QualityDataAvailable || incoming.QualityDataAvailable,
            QualityCompleteness = adoptQuality ? incoming.QualityCompleteness : saved.QualityCompleteness,
            QualitySource = adoptQuality ? incoming.QualitySource : saved.QualitySource,
            Succeeded = terminalCorrection ? incoming.Succeeded : saved.Succeeded,
            // Reservation occurrence matching is performed before this merge. Verified new origin evidence
            // updates provenance, including an exclusion; unverified Host replays retain saved provenance.
            ReservationOriginKnown = saved.ReservationOriginKnown || incoming.ReservationOriginKnown,
            ReservationIntent = incoming.ReservationOriginKnown ? incoming.ReservationIntent : saved.ReservationIntent,
            ReservationSource = AIrhythmPreferenceOriginPolicy.IsRecoverySource(saved.ReservationSource)
                ? saved.ReservationSource : incoming.ReservationOriginKnown ? incoming.ReservationSource : saved.ReservationSource,
            ReservationCreatedAt = saved.ReservationCreatedAt ?? incoming.ReservationCreatedAt
        };
    }

    // Keep source text only for unresolved quality evidence. All other raw text stays
    // in the original revision-checked month, including line breaks and null fields.
    private static AIrhythmRecordingFact CompactStoredFact(AIrhythmRecordingFact row)
        => CompactWithEvidence(row, null);

    private static AIrhythmRecordingFact CompactWithEvidence(AIrhythmRecordingFact row, ArchivedProgramme? cached)
    {
        if (row.Archive is not null) throw new InvalidOperationException("Expected complete recording");
        if (row.Summary is null && row.Detail is null && row.ExtendedItems is null) return row;
        if (AIrhythmRecoveryEvidencePolicy.IsDefective(ProjectRecording(row))) return row;
        var archive = cached ?? new ArchivedProgramme(row.Summary is not null, row.Detail is not null,
            row.ExtendedItems is not null,
            string.Empty,
            AIrhythmRecommendationEngine.ArchivedContributors(row.ExtendedItems));
        return row with { Summary = null, Detail = null, ExtendedItems = null, Archive = archive };
    }

    private static AIrhythmRecordingFact RestoreProgramme(AIrhythmRecordingFact row, AIrhythmRecordingFact original)
    {
        if (row.Archive is not { } archive) return row;
        if (!string.Equals(row.Identity, CanonicalRecordingFactIdentity(original), StringComparison.OrdinalIgnoreCase)
            || RecordingFactMonthKey(row) != RecordingFactMonthKey(original)
            || (archive.HasSummary ? original.Summary is null : original.Summary is not null && original.Summary != row.Summary)
            || (archive.HasDetail ? original.Detail is null : original.Detail is not null && original.Detail != row.Detail)
            || (archive.HasExtended ? original.ExtendedItems is null : original.ExtendedItems is not null && original.ExtendedItems != row.ExtendedItems))
            throw new InvalidOperationException("Recording detail source mismatch");
        return row with { Summary = original.Summary ?? row.Summary, Detail = original.Detail ?? row.Detail,
            ExtendedItems = original.ExtendedItems ?? row.ExtendedItems, Archive = null };
    }

    // This derived cache never supplies identities, quality, reservation origins or original text.
    // Read the canonical month first: the SDK exposes no revision-only storage operation.
    private const string ProgrammeIndexNamespace = "recordingProgrammeIndex";
    private sealed record ProgrammeIndex(string SourceHash, string EvidenceHash,
        ArchivedProgramme?[] Evidence, int Schema, int ContributorVersion, string Culture);

    private static string ProgrammeDigest(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string EvidenceDigest(ArchivedProgramme?[] evidence)
        => ProgrammeDigest(JsonSerializer.Serialize(evidence, JsonOptions));

    private static ProgrammeIndex? ReadProgrammeIndex(ITvAirPluginRuntimeContext context,
        string month, string sourceHash, AIrhythmRecordingFact[] rows)
    {
        try
        {
            var result = context.Storage.Get(ProgrammeIndexNamespace, month);
            if (!result.Succeeded || result.Value?.Value?.ToString() is not string json) return null;
            var index = JsonSerializer.Deserialize<ProgrammeIndex>(json, JsonOptions);
            if (index is null || index.Schema != 1 || index.ContributorVersion != ContributorLogicVersion
                || index.Culture != CultureInfo.CurrentCulture.Name || index.SourceHash != sourceHash
                || index.Evidence is null || index.Evidence.Length != rows.Length
                || index.EvidenceHash != EvidenceDigest(index.Evidence)) return null;
            for (int n = 0; n < rows.Length; n++)
            {
                if (index.Evidence[n] is not { } evidence) continue;
                var row = rows[n];
                if (evidence.HasSummary != (row.Summary is not null)
                    || evidence.HasDetail != (row.Detail is not null)
                    || evidence.HasExtended != (row.ExtendedItems is not null)
                    || evidence.Contributors is null || evidence.DescriptionGenre is null) return null;
            }
            return index;
        }
        catch (Exception) { return null; }
    }

    private static void SaveProgrammeIndex(ITvAirPluginRuntimeContext context, string month,
        string sourceHash, ArchivedProgramme?[] evidence)
    {
        if (!evidence.Any(x => x is not null)) return;
        try
        {
            var index = new ProgrammeIndex(sourceHash, EvidenceDigest(evidence), evidence, 1,
                ContributorLogicVersion, CultureInfo.CurrentCulture.Name);
            var stored = context.Storage.Set(ProgrammeIndexNamespace, month, JsonSerializer.Serialize(index, JsonOptions));
            if (!stored.Succeeded) throw new InvalidOperationException("Index unavailable");
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"PROGRAMME_INDEX_WRITE month={month} rows={evidence.Length} indexed={evidence.Count(x => x is not null)} result=STORED");
#endif
        }
        catch (Exception)
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"RECORDING_PROGRAMME_INDEX month={month} result=DEFERRED source=recordingFacts");
#endif
        }
    }

    private static void RestoreMonth(ITvAirPluginRuntimeContext context, string month,
        long? expectedRevision, AIrhythmRecordingFact[] rows)
    {
        if (!rows.Any(x => x.Archive is not null)) return;
        var entry = context.Storage.Get(RecordingFactStorageNamespace, month);
        if (!entry.Succeeded || entry.Value is null || entry.Value.Revision != expectedRevision
            || entry.Value.Value?.ToString() is not string json)
            throw new InvalidOperationException("Recording source month changed");
        var original = (JsonSerializer.Deserialize<AIrhythmRecordingFact[]>(json, JsonOptions)
            ?? throw new InvalidOperationException("Missing recording month"))
            .ToDictionary(CanonicalRecordingFactIdentity, StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < rows.Length; index++)
            if (rows[index].Archive is not null)
                rows[index] = RestoreProgramme(rows[index], original[rows[index].Identity]);
    }

    private static string RecordingFactMonthKey(AIrhythmRecordingFact fact)
        => (fact.ActualStart ?? fact.Start).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static DateTimeOffset? GetDataResetCutoff(ITvAirPluginRuntimeContext context)
    {
        lock (Gate)
        {
            if (_dataResetCutoffLoaded)
                return _dataResetCutoff;
        }

        DateTimeOffset? cutoff = null;
        try
        {
            var result = context.Storage.Get(DataLifecycleStorageNamespace, DataResetCutoffStorageKey);
            var json = result.Succeeded ? result.Value?.Value?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(json))
                cutoff = JsonSerializer.Deserialize<AIrhythmDataResetMarker>(json, JsonOptions)?.ResetAt;
        }
        catch { }

        lock (Gate)
        {
            if (!_dataResetCutoffLoaded)
            {
                _dataResetCutoff = cutoff;
                _dataResetCutoffLoaded = true;
            }
            return _dataResetCutoff;
        }
    }

    private static void SetDataResetCutoffCache(DateTimeOffset? cutoff)
    {
        lock (Gate)
        {
            _dataResetCutoff = cutoff;
            _dataResetCutoffLoaded = true;
        }
    }

    private static readonly Dictionary<string, HashSet<string>> FactMonths = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<string>> FactsByReservation = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> UnverifiedMonthWrites = new(StringComparer.Ordinal);
    private static readonly HashSet<string> PendingOriginChecks = new(StringComparer.OrdinalIgnoreCase);
    private static TvAirRecordingHistoryDto[]? _finalizedView;
    private static TvAirRecordingHistoryDto[]? _admittedView;

    // Only this published array has copy-on-change semantics. Caller-owned
    // collections still require full signature and causal validation.
    internal static bool IsCurrentAdmittedView(IReadOnlyList<TvAirRecordingHistoryDto> rows)
    {
        lock (Gate) return _recordingFactsLoaded && ReferenceEquals(rows, _admittedView);
    }
    private static TvAirRecordingHistoryDto[]? _countedView;
    private static long _countedRevision;

    // All updates run under Gate. Immutable arrays may outlive a subsequent change.
    private static void IndexFact(AIrhythmRecordingFact fact, AIrhythmRecordingFact? previous)
    {
        static void Add(Dictionary<string, HashSet<string>> groups, string group, string key)
        {
            if (!groups.TryGetValue(group, out var keys))
                groups[group] = keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            keys.Add(key);
        }
        if (previous is not null)
        {
            FactMonths[RecordingFactMonthKey(previous)].Remove(previous.Identity);
            if (!string.IsNullOrWhiteSpace(previous.ReservationId))
                FactsByReservation[previous.ReservationId].Remove(previous.Identity);
        }
        Add(FactMonths, RecordingFactMonthKey(fact), fact.Identity);
        if (!string.IsNullOrWhiteSpace(fact.ReservationId))
            Add(FactsByReservation, fact.ReservationId, fact.Identity);
        PendingOriginChecks.Add(fact.Identity);
        _admittedView = _finalizedView = null;
    }

    private static void ClearRecordingIndexes()
    {
        _archiveCleanupContext = null;
        FactMonths.Clear();
        UnverifiedMonthWrites.Clear();
        FactsByReservation.Clear();
        PendingOriginChecks.Clear();
        _countedView = null;
        _admittedView = _finalizedView = null;
    }

    private static TvAirRecordingHistoryDto[] FinalizedView()
        => _finalizedView ??= RecordingFacts.Values.Where(x => x.ResultFinalized)
            .Select(FromRecordingFact).ToArray();

    private static bool EnsureRecordingFactsLoaded(ITvAirPluginRuntimeContext context)
    {
        lock (Gate) if (_recordingFactsLoaded) return true;
        lock (RecordingFactsPersistenceGate) return LoadRecordingMonths(context);
    }

    private static bool LoadRecordingMonths(ITvAirPluginRuntimeContext context)
    {
        lock (Gate)
        {
            if (_recordingFactsLoaded)
                return true;
        }

        var loaded = new Dictionary<string, AIrhythmRecordingFact>(StringComparer.OrdinalIgnoreCase);
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        var migratedMonths = new HashSet<string>(StringComparer.Ordinal);
        var resetCutoff = GetDataResetCutoff(context);
        try
        {
            foreach (var key in context.Storage.ListKeys(RecordingFactStorageNamespace))
            {
                var entry = context.Storage.Get(RecordingFactStorageNamespace, key);
                if (!entry.Succeeded || entry.Value is null)
                    throw new InvalidOperationException("Recording fact chunk read failed");
                var json = entry.Value.Value?.ToString();
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidOperationException("Recording fact chunk missing");
                revisions.Add(key, entry.Value.Revision);
                var facts = JsonSerializer.Deserialize<AIrhythmRecordingFact[]>(json, JsonOptions)
                    ?? throw new InvalidOperationException("Recording fact chunk invalid");
                var sourceHash = ProgrammeDigest(json);
                var index = ReadProgrammeIndex(context, key, sourceHash, facts);
                var evidence = index?.Evidence ?? new ArchivedProgramme?[facts.Length];
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"PROGRAMME_INDEX_READ month={key} rows={facts.Length} result={(index is not null ? "REUSED" : "PARSE")} summary={facts.Count(x => x.Summary is not null)} detail={facts.Count(x => x.Detail is not null)} extended={facts.Count(x => x.ExtendedItems is not null)}");
#endif
                for (var n = 0; n < facts.Length; n++)
                {
                    var fact = facts[n];
                    if (string.IsNullOrWhiteSpace(fact.Identity))
                        throw new InvalidOperationException("Recording fact identity missing");
                    if (RecordingFactMonthKey(fact) != key)
                        throw new InvalidOperationException("Recording fact stored in wrong month");
                    if (resetCutoff is not null && (fact.ActualStart ?? fact.Start) < resetCutoff.Value)
                        continue;
                    var identity = CanonicalRecordingFactIdentity(fact);
                    var canonical = fact.Identity == identity ? fact : fact with { Identity = identity };
                    canonical = CompactWithEvidence(canonical, evidence[n]);
                    evidence[n] = canonical.Archive;
                    if (!loaded.TryAdd(identity, canonical))
                        throw new InvalidOperationException("Distinct recording rows share a canonical identity");
                    if (fact.Identity != identity)
                        migratedMonths.Add(key);
                }
                if (index is null && !migratedMonths.Contains(key))
                    SaveProgrammeIndex(context, key, sourceHash, evidence);
            }
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            // 保存・読込 — Never promote an incomplete read into the persisted source of truth. The next normal snapshot
            // may safely retry loading the entire set.
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"recording fact store load failed type={ex.GetType().Name} action=defer_without_overwrite");
            #endif
            return false;
        }

        var usageReceiptAliasesAdded = false;
        lock (Gate)
        {
            if (!ReferenceEquals(_runtimeContext, context)) return false;
            if (!_recordingFactsLoaded)
            {
                foreach (var pair in loaded)
                {
                    RecordingFacts[pair.Key] = pair.Value;
                    IndexFact(pair.Value, null);
                    // The historical counted receipt belongs to this exact stored recording, not to
                    // a different programme which only happened to reuse the v2 identity.
                    var legacyReceipt = UsageRecordingLedgerKey(LegacyRecordingFactIdentity(pair.Value));
                    if (_usageTotalsInitialized && UsageCountedRecordingKeys.Contains(legacyReceipt)
                        && UsageCountedRecordingKeys.Add(UsageRecordingLedgerKey(pair.Key)))
                        usageReceiptAliasesAdded = true;
                }
                foreach (var pair in revisions)
                    RecordingFactChunkRevisions[pair.Key] = pair.Value;
                RecordingFactsDirtyMonths.UnionWith(migratedMonths);
                _recordingFactsLoaded = true;
                if (usageReceiptAliasesAdded)
                {
                    _usageRecordingLedgerRevision++;
                    _usageTotalsDirty = true;
                }
            }
        }
        if (usageReceiptAliasesAdded)
            PersistUsageCounterState(context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"recording fact store loaded facts={loaded.Count} chunks={revisions.Count} identityMigratedMonths={migratedMonths.Count} identityVersion=3 policy=archive_delta_verified");
#endif
        return true;
    }

    private static void PersistRecordingFactChunks(ITvAirPluginRuntimeContext context, IReadOnlyCollection<string> monthKeys)
    {
        lock (Gate)
        {
            if (!_recordingFactsLoaded || !ReferenceEquals(_runtimeContext, context)) return;
            RecordingFactsDirtyMonths.UnionWith(monthKeys);
        }

        // 保存・読込 — Serialize writes to the same month. Never clear the dirty marker when an event has updated the
        // source facts while a previous snapshot was written.
        lock (RecordingFactsPersistenceGate)
        {
            string[] months;
            lock (Gate) months = RecordingFactsDirtyMonths.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            foreach (var month in months)
            {
                AIrhythmRecordingFact[] rows;
                long generation;
                long? expectedRevision;
                lock (Gate)
                {
                    RecordingFactChunkRevisions.TryGetValue(month, out var knownRevision);
                    expectedRevision = RecordingFactChunkRevisions.ContainsKey(month) ? knownRevision : null;
                    generation = _recordingFactsGeneration;
                    rows = FactMonths[month].Select(key => RecordingFacts[key])
                        .OrderBy(x => x.ActualStart ?? x.Start)
                        .ThenBy(x => x.Identity, StringComparer.Ordinal)
                        .ToArray();
                }
                try
                {
                    // Set can commit even if its immediate readback fails. A retry may advance
                    // the expected revision only for the exact content written by this session.
                    string? pending;
                    lock (Gate) UnverifiedMonthWrites.TryGetValue(month, out pending);
                    if (pending is not null)
                    {
                        var stored = context.Storage.Get(RecordingFactStorageNamespace, month);
                        if (!stored.Succeeded || stored.Value is null || stored.Value.Value?.ToString() is not string source
                            || ProgrammeDigest(source) != pending)
                            throw new InvalidOperationException("Cannot verify previous recording write");
                        expectedRevision = stored.Value.Revision;
                        lock (Gate) RecordingFactChunkRevisions[month] = stored.Value.Revision;
                    }
                    var savedRefs = (AIrhythmRecordingFact[])rows.Clone();
                    RestoreMonth(context, month, expectedRevision, rows);
                    var compact = new AIrhythmRecordingFact[rows.Length];
                    for (int n = 0; n < rows.Length; n++)
                    {
                        var previous = savedRefs[n];
                        compact[n] = previous.Archive is not null && previous.Summary is null
                            && previous.Detail is null && previous.ExtendedItems is null
                            && !AIrhythmRecoveryEvidencePolicy.IsDefective(FromRecordingFact(previous))
                            ? previous : CompactStoredFact(rows[n]);
                    }
                    var json = JsonSerializer.Serialize(rows, JsonOptions);
                    // 処理条件 — A failed or stale read cannot authorize replacing a complete historical month. Bound updates to
                    // the loaded source revision.
                    if (expectedRevision is null && context.Storage.Exists(RecordingFactStorageNamespace, month))
                        throw new InvalidOperationException("Recording fact month changed since load");
                    var written = context.Storage.Set(RecordingFactStorageNamespace, month, json, expectedRevision: expectedRevision);
                    if (!written.Succeeded)
                        throw new InvalidOperationException("Recording fact chunk write failed");
                    var digest = ProgrammeDigest(json);
                    lock (Gate) UnverifiedMonthWrites[month] = digest;
                    var readback = context.Storage.Get(RecordingFactStorageNamespace, month);
                    if (!readback.Succeeded || readback.Value is null ||
                        !string.Equals(readback.Value.Value?.ToString(), json, StringComparison.Ordinal))
                        throw new InvalidOperationException("Recording fact chunk verification failed");
                    lock (Gate)
                    {
                        if (!ReferenceEquals(context, _runtimeContext) || !_recordingFactsLoaded) continue;
                        RecordingFactChunkRevisions[month] = readback.Value.Revision;
                        UnverifiedMonthWrites.Remove(month);
                        for (int n = 0; n < compact.Length; n++)
                        {
                            var prior = savedRefs[n];
                            if (ReferenceEquals(prior, compact[n])) continue;
                            if (RecordingFacts.TryGetValue(prior.Identity, out var current)
                                && ReferenceEquals(current, prior))
                            {
                                RecordingFacts[prior.Identity] = compact[n];
                                _admittedView = _finalizedView = null;
                            }
                        }
                        if (_recordingFactsGeneration == generation)
                            RecordingFactsDirtyMonths.Remove(month);
                    }
                    SaveProgrammeIndex(context, month, digest, compact.Select(x => x.Archive).ToArray());
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"RECORDING_QUALITY_CHUNK_READBACK result=MATCH month={month} rows={rows.Length} bytes={json.Length} mutation=none");
#endif
                }
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                catch (Exception ex)
                #else
                catch (Exception)
                #endif
                {
                    // Host連携 — Retain dirty months and retry during subsequent normal reads/events.
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"recording fact store persist deferred chunk={month} type={ex.GetType().Name}");
                    #endif
                }
            }
        }
    }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
    // 録画実績・復旧 — Snapshot-only diagnostics: no new timers, no additional full-history storage scan. Never log
    // recording IDs or absolute file paths.
    private static void ReportRecordingQualityPersistence(
        IReadOnlyList<TvAirRecordingHistoryDto> persisted,
        IReadOnlyList<TvAirRecordingHistoryDto> host,
        IReadOnlyList<TvAirRecordingHistoryDto> recovery)
    {
        var available = 0;
        var abnormal = 0;
        var unavailable = 0;
        var samples = new List<TvAirRecordingHistoryDto>(6);
        foreach (var fact in persisted)
        {
            if (!fact.QualityDataAvailable) { unavailable++; continue; }
            available++;
            if (!AIrhythmRecoveryEvidencePolicy.HasAbnormalQuality(fact))
                continue;
            abnormal++;
            // 文字列解析 — Bounded recent samples, not a title-specific watch list.
            if (samples.Count < 6) samples.Add(fact);
        }
        var hostAvailable = host.Count(x => x.QualityDataAvailable);
        WriteDeveloperLog($"RECORDING_QUALITY_PERSISTENCE result=OBSERVED persisted={persisted.Count} qualityAvailable={available} qualityUnknown={unavailable} abnormal={abnormal} host={host.Count} hostQualityAvailable={hostAvailable} recoveryCandidates={recovery.Count} sampling=first_six_recent_abnormal action=diagnostic_only");
        foreach (var item in samples)
        {
            var date = (item.ActualStart ?? item.Start).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            WriteDeveloperLog($"RECORDING_QUALITY_PERSISTENCE_SAMPLE station={item.ServiceName} programme={item.ProgramTitle} started={date} drop={item.DropCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} cc={item.ErrorCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} scrambleTs={item.ScrambleCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} scrambleTarget={item.TargetServiceScrambleCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} source={item.QualitySource} action=diagnostic_only");
        }
    }
#endif

    // 録画実績・復旧 — Recovery records remain immutable evidence of separate attempts, including after a later
    // clean replacement. Monthly storage writes touch changed buckets only. Episode-ambiguous titles are not
    // treated as confirmed episode matches and do not trigger automatic reservations. Indexed resolution
    // state remains a separate development item.
    // One strict episode syntax for both the durable journal and the recovery display. A generic
    // "ep" within an unrelated film title is never an episode without an adjacent number.
    private const int RecoveryLookupSchema = 8;
    internal const string RecoveryEpisodeMarkerPattern =
        @"(?:[#＃♯]\s*(?<number>[0-9]{1,4})(?![0-9])|第\s*(?<number>[0-9]{1,4})\s*(?:話|章)|(?:episode|ep\.?)\s*(?<number>[0-9]{1,4})(?![0-9])|(?<number>[0-9]{1,4})\s*話)";

    // 録画実績・復旧 — Some listings contract a multi-episode span as 第1・2話 or 第1・第2話.
    // The first number has no standalone 話 marker, so counting parsed episode markers alone would
    // incorrectly admit only the last number. Such a broadcast is never a single-episode recovery fact.
    private const string RecoveryContractedEpisodeGroupPattern =
        @"(?:第\s*[0-9]{1,4}|[0-9]{1,4})(?:\s*(?:話|章))?\s*(?:[-~〜～–—－]|[,，、・･/／&＆+＋])\s*(?:第\s*)?[0-9]{1,4}\s*(?:話|章)";

    private static readonly AIrhythmTitleTransformCache<string, string> RecoveryTexts = new();
    internal static string RecoveryText(string title)
        => RecoveryTexts.GetOrAdd(title, title.Length, static raw => AIrhythmRecommendationEngine.NormalizeRepeatedOrdinal(AIrhythmRecommendationEngine.NormalizeBroadcastEnvelope(raw.Normalize(NormalizationForm.FormKC))));

    private static readonly Regex ContractedEpisodes = new(RecoveryContractedEpisodeGroupPattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EpisodeMarker = new(RecoveryEpisodeMarkerPattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool HasContractedRecoveryEpisodeGroup(string? title)
        => !string.IsNullOrWhiteSpace(title)
            && ContractedEpisodes.IsMatch(RecoveryText(title));

    internal static bool HasRecoveryEpisodeSyntax(string? title)
        => !string.IsNullOrWhiteSpace(title)
            && EpisodeMarker.IsMatch(RecoveryText(title));

    // Cache only the deterministic title transform. Never retain a recording or its quality.
    private static readonly AIrhythmTitleTransformCache<(string Title, string Culture), string> RecoveryEpisodeKeys = new();

    internal static bool TryRecoveryEpisodeKey(string? title, out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(title)) return false;
        key = RecoveryEpisodeKeys.GetOrAdd((title, CultureInfo.CurrentCulture.Name), title.Length,
            static input => ParseRecoveryEpisodeKey(input.Title, out var parsed) ? parsed : string.Empty);
        return key.Length != 0;
    }

    internal static bool TrySingleEpisodeMarker(string normalized, Match match, out int number)
    {
        number = 0;
        if (!match.Success || match.NextMatch().Success) return false;
        if (HasContractedRecoveryEpisodeGroup(normalized)) return false;
        // 録画実績・復旧 — A broadcast carrying several episodes is not a single-episode identity. In particular #1-12,
        // #1~12, #1,2, #1/#2 and 第1～3話 must not silently degrade to episode 1. Never expand ranges into separate
        // recovery matches: they require independent recording-quality evidence.
        if (Regex.IsMatch(normalized,
            @"(?:[#＃♯]\s*\d{1,4}|(?:episode|ep\.?)\s*\d{1,4}|第\s*\d{1,4}\s*(?:話|章)?|\d{1,4}\s*話)\s*(?:[-~〜～–—－]|[,，、/／&＆+＋])\s*(?:(?:[#＃♯]|(?:episode|ep\.?)|第)\s*)?\d{1,4}",
            RegexOptions.IgnoreCase))
            return false;
        if (!int.TryParse(match.Groups["number"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out number) || number < 1)
            return false;
        return true;
    }

    private static bool ParseRecoveryEpisodeKey(string title, out string key)
    {
        key = string.Empty;
        var normalized = RecoveryText(title);
        var match = EpisodeMarker.Match(normalized);
        if (!TrySingleEpisodeMarker(normalized, match, out var number)) return false;
        var stem = AIrhythmRecommendationEngine.StripNonIdentityBroadcastAnnotations(normalized[..match.Index]);
        // 作品識別 — Retain season and edition markers in the stem: never merge an episode from a different season
        // because its numeric episode happens to match.
        var compact = AIrhythmRecommendationEngine.EpisodeStem(stem);
        if (compact.Length == 0) return false;
        key = compact + "#" + number.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    // Keep both forms from the same parse: lookup uses the compact key,
    // while title comparisons need the original boundaries before the range.
    internal readonly record struct RecoveryRange(string TitleStem, string Stem, int First, int Last);
    private static readonly AIrhythmTitleTransformCache<(string Title, string Culture), RecoveryRange?> RecoveryRanges = new();

    internal static RecoveryRange? ReadRecoveryRange(string? title)
        => string.IsNullOrWhiteSpace(title) ? null
            : RecoveryRanges.GetOrAdd((title, CultureInfo.CurrentCulture.Name), title.Length,
                static input => ParseRecoveryRange(RecoveryText(input.Title)));

    internal static bool TryRecoveryMultiEpisodeRange(string? title, out string stem, out int first, out int last)
    {
        var range = ReadRecoveryRange(title);
        stem = range?.Stem ?? string.Empty;
        first = range?.First ?? 0;
        last = range?.Last ?? 0;
        return range.HasValue;
    }

    private static readonly Regex ContinuousRange = new(
        @"(?:[#♯]\s*(?<a>[0-9]{1,4})|第\s*(?<a>[0-9]{1,4})\s*(?:話|章)?)\s*[-~〜～–—－]\s*(?:[#♯第]\s*)?(?<b>[0-9]{1,4})(?![0-9])(?:\s*(?:話|章))?",
        RegexOptions.CultureInvariant);
    private static readonly Regex ExtraRangeMember = new(
        @"^\s*[-~〜～–—－,、・/&+]\s*(?:[#♯第]\s*)?[0-9]|^\s*(?:期|部|シーズン|シリーズ)",
        RegexOptions.CultureInvariant);

    private static RecoveryRange? ParseRecoveryRange(string normalized)
    {
        var range = ContinuousRange.Match(normalized);
        if (!range.Success || !int.TryParse(range.Groups["a"].Value, out var first)
            || !int.TryParse(range.Groups["b"].Value, out var last)
            || first < 1 || last <= first || last - first > 99) return null;
        var before = normalized[..range.Index];
        var after = normalized[(range.Index + range.Length)..];
        // Check separately so removal cannot splice two unrelated fragments.
        if (EpisodeMarker.IsMatch(before) || EpisodeMarker.IsMatch(after)
            || ContinuousRange.IsMatch(before) || ContinuousRange.IsMatch(after)
            || ExtraRangeMember.IsMatch(after)) return null;
        var titleStem = AIrhythmRecommendationEngine.StripNonIdentityBroadcastAnnotations(before).Trim();
        var stem = AIrhythmRecommendationEngine.EpisodeStem(titleStem);
        return stem.Length == 0 ? null : new RecoveryRange(titleStem, stem, first, last);
    }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
    private static int RecoveryJournalCount()
    {
        if (!_recoveryLazyIndexed) return RecoveryAttempts.Count;
        var keys = _verifiedRecoveryLookup.Select(x => x.Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _recoveryIndexedTotal + RecoveryAttempts.Values.Count(x => !keys.Contains(x.Identity));
    }

    // 録画実績・復旧 — Read-only recovery candidate detection. Construct a snapshot-local hash index of future EPG
    // events; never reserve, resolve, or mutate recovery evidence here. No extra I/O, timers, background
    // tasks, or network requests.
    private static void AuditRecoveryEpgCandidates(
        ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirProgramEventDto> futureEvents,
        IReadOnlySet<string> admittedRecoveryIdentities)
    {
        AIrhythmRecoveryAttempt[] attempts = Array.Empty<AIrhythmRecoveryAttempt>();
        AIrhythmRecoveryLookupEntry[] lookup;
        bool usedVerifiedLookup;
        int journalCount;
        lock (Gate)
        {
            if (!_recoveryAttemptsLoaded) return;
            journalCount = RecoveryJournalCount();
            usedVerifiedLookup = _recoveryLookupChecked && _verifiedRecoveryLookup.Length == journalCount
                && (_recoveryLazyIndexed || _verifiedRecoveryLookup.All(e => RecoveryAttempts.ContainsKey(e.Identity)));
            lookup = usedVerifiedLookup ? _verifiedRecoveryLookup.ToArray() : Array.Empty<AIrhythmRecoveryLookupEntry>();
            if (!usedVerifiedLookup) attempts = RecoveryAttempts.Values.ToArray();
        }
        // Legacy journal entries are not authorization. Only this capture's verified
        // non-program recordings may participate in recovery lookups and diagnostics.
        if (usedVerifiedLookup)
            lookup = lookup.Where(x => admittedRecoveryIdentities.Contains(x.Identity)).ToArray();
        else
            attempts = attempts.Where(x => admittedRecoveryIdentities.Contains(
                CanonicalRecoveryAttemptIdentity(x))).ToArray();
        journalCount = usedVerifiedLookup ? lookup.Length : attempts.Length;
        var byEpisode = new Dictionary<string, List<TvAirProgramEventDto>>(StringComparer.Ordinal);
        var indexedEvents = 0;
        foreach (var programme in futureEvents)
        {
            if (!TryRecoveryEpisodeKey(programme.Title, out var episode)) continue;
            if (!byEpisode.TryGetValue(episode, out var matches))
                byEpisode[episode] = matches = new List<TvAirProgramEventDto>(1);
            matches.Add(programme);
            indexedEvents++;
        }
        // 作品識別 — Narrow the verified index using only compact episode keys before materializing any canonical
        // record. A match with a range is only a coverage hint, not a repair.
        var ranges = new Dictionary<string, List<(TvAirProgramEventDto Event, int First, int Last)>>(StringComparer.Ordinal);
        foreach (var programme in futureEvents)
        {
            if (!TryRecoveryMultiEpisodeRange(programme.Title, out var stem, out var first, out var last)) continue;
            if (!ranges.TryGetValue(stem, out var collection))
                ranges[stem] = collection = new List<(TvAirProgramEventDto, int, int)>();
            collection.Add((programme, first, last));
        }
        var indexedIdentified = lookup.Count(e => e.EpisodeKey.Length != 0);
        var indexedUnresolved = lookup.Length - indexedIdentified;
        var fetchedMonths = 0;
        var fetchedRows = 0;
        if (usedVerifiedLookup)
        {
            var possibleRows = lookup.Where(e => e.EpisodeKey.Length != 0 &&
                ((byEpisode.TryGetValue(e.EpisodeKey, out var programmes) &&
                    programmes.Any(x => x.Start > e.ScheduledStartTime)) ||
                 (e.EpisodeKey.LastIndexOf('#') is var cut && cut > 0 &&
                    int.TryParse(e.EpisodeKey[(cut + 1)..], out var episodeNumber) &&
                    ranges.TryGetValue(e.EpisodeKey[..cut], out var coveredRanges) &&
                    coveredRanges.Any(x => episodeNumber >= x.First && episodeNumber <= x.Last &&
                        x.Event.Start > e.ScheduledStartTime)))).ToArray();
            if (possibleRows.Length != 0)
            {
                try
                {
                    // 作品識別 — Fetch only months containing possible matches; validate every requested identity against the
                    // already verified index. Never trust a sidecar alone.
                    var selected = new List<AIrhythmRecoveryAttempt>();
                    foreach (var group in possibleRows.GroupBy(x => x.Month, StringComparer.Ordinal))
                    {
                        var stored = context.Storage.Get(RecoveryAttemptStorageNamespace, group.Key);
                        if (!stored.Succeeded || stored.Value?.Value is null)
                            throw new InvalidOperationException("Recovery month selective read failed");
                        var rows = JsonSerializer.Deserialize<AIrhythmRecoveryAttempt[]>(
                            stored.Value.Value.ToString() ?? "", JsonOptions)
                            ?? throw new InvalidOperationException("Recovery month invalid");
                        fetchedMonths++;
                        fetchedRows += rows.Length;
                        var byId = rows.Where(x => !string.IsNullOrWhiteSpace(x.Identity))
                            .GroupBy(x => x.Identity, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(x => x.Key, x => x.Last(), StringComparer.OrdinalIgnoreCase);
                        foreach (var entry in group)
                        {
                            if (!byId.TryGetValue(entry.Identity, out var record) ||
                                record.ScheduledStartTime != entry.ScheduledStartTime ||
                                !string.Equals(TryRecoveryEpisodeKey(record.ProgramTitle, out var key) ? key : "",
                                    entry.EpisodeKey, StringComparison.Ordinal))
                                throw new InvalidOperationException("Recovery selective identity mismatch");
                            selected.Add(record);
                        }
                    }
                    attempts = selected.ToArray();
                }
                catch (Exception ex)
                {
                    // 処理条件 — A partial month cannot make an old attempt disappear.
                    usedVerifiedLookup = false;
                    lock (Gate) attempts = RecoveryAttempts.Values
                        .Where(x => admittedRecoveryIdentities.Contains(CanonicalRecoveryAttemptIdentity(x))).ToArray();
                    // 処理条件 — A failed lazy read cannot silently hide old attempts. Disable this diagnostic pass until the
                    // full canonical path is available.
                    if (_recoveryLazyIndexed) return;
                    WriteDeveloperLog($"RECOVERY_MONTH_SELECTIVE result=FALLBACK type={ex.GetType().Name} selection=canonical_all");
                }
            }
        }
        WriteDeveloperLog($"RECOVERY_MONTH_SELECTIVE result=OBSERVED selection={(usedVerifiedLookup ? "verified_filtered" : "canonical_fallback")} indexedAttempts={journalCount} prefilterCandidates={(usedVerifiedLookup ? attempts.Length : -1)} loadedMonths={fetchedMonths} loadedRows={fetchedRows} canonicalResident={(!_recoveryLazyIndexed).ToString()} noReservation=True noResolution=True");
        var identified = usedVerifiedLookup ? indexedIdentified : 0;
        var unresolved = usedVerifiedLookup ? indexedUnresolved : 0;
        var possible = 0;
        var distinctCandidates = new HashSet<string>(StringComparer.Ordinal);
        var reported = 0;
        foreach (var attempt in attempts)
        {
            if (!TryRecoveryEpisodeKey(attempt.ProgramTitle, out var episode))
            {
                if (!usedVerifiedLookup) unresolved++;
                continue;
            }
            if (!usedVerifiedLookup) identified++;
            if (!byEpisode.TryGetValue(episode, out var matches)) continue;
            foreach (var candidate in matches)
            {
                // 処理条件 — Never infer a replacement from the original broadcast or an earlier airing.
                if (candidate.Start <= attempt.ScheduledStartTime) continue;
                var unique = episode + "|" + candidate.NetworkId + ":" + candidate.TransportStreamId
                    + ":" + candidate.ServiceId + ":" + candidate.EventNumber + ":" + candidate.Start.UtcTicks;
                if (!distinctCandidates.Add(unique)) continue;
                possible++;
                if (reported++ < 6)
                    WriteDeveloperLog($"RECOVERY_EPG_CANDIDATE sourceStation={attempt.ServiceName} sourceProgramme={attempt.ProgramTitle} sourceScheduled={attempt.ScheduledStartTime:yyyy-MM-dd HH:mm} candidateStation={candidate.ServiceName} candidateProgramme={candidate.Title} candidateStart={candidate.Start:yyyy-MM-dd HH:mm} identity={episode} status=UNVERIFIED noReservation=True noResolution=True");
            }
        }
        // 録画実績・復旧 — Separate coverage-only hints from exact single-episode candidates. This scan is bounded to
        // the already loaded future EPG snapshot and does not cross-join the full recording history with each
        // programme.
        var covered = 0;
        var coverageSamples = 0;
        var coveredUnique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attempt in attempts)
        {
            if (!TryRecoveryEpisodeKey(attempt.ProgramTitle, out var episode)) continue;
            var cut = episode.LastIndexOf('#');
            if (cut <= 0 || !int.TryParse(episode[(cut + 1)..], out var number)
                || !ranges.TryGetValue(episode[..cut], out var collection)) continue;
            foreach (var range in collection)
            {
                if (number < range.First || number > range.Last || range.Event.Start <= attempt.ScheduledStartTime) continue;
                var unique = episode + "|" + range.Event.NetworkId + ":" + range.Event.TransportStreamId
                    + ":" + range.Event.ServiceId + ":" + range.Event.EventNumber + ":" + range.Event.Start.UtcTicks;
                if (!coveredUnique.Add(unique)) continue;
                covered++;
                if (coverageSamples++ < 6)
                    WriteDeveloperLog($"RECOVERY_EPG_MULTIPART_SAMPLE sourceStation={attempt.ServiceName} sourceProgramme={attempt.ProgramTitle} sourceScheduled={attempt.ScheduledStartTime:yyyy-MM-dd HH:mm} candidateStation={range.Event.ServiceName} candidateProgramme={range.Event.Title} candidateStart={range.Event.Start:yyyy-MM-dd HH:mm} includedEpisode={number} status=COVERAGE_HINT_ONLY qualityPerEpisode=UNKNOWN noReservation=True noResolution=True");
            }
        }
        WriteDeveloperLog($"RECOVERY_EPG_MULTIPART result=OBSERVED indexedRangeProgrammes={ranges.Values.Sum(x => x.Count)} indexedStems={ranges.Count} coverageHints={covered} action=diagnostic_only automaticReservation=False recoveryMutation=False");
        WriteDeveloperLog($"RECOVERY_EPISODE_EPG_AUDIT result=OBSERVED recoveryAttempts={journalCount} lookupSelection={(usedVerifiedLookup ? "verified" : "canonical_fallback")} identified={identified} unresolved={unresolved} futureEvents={futureEvents.Count} indexedEvents={indexedEvents} indexedEpisodeKeys={byEpisode.Count} possibleEpisodeKeys={possible} sampleLimit=6 scope=snapshot_only matching=exact_episode_stem_number auditScope=episode_only_not_shelf ambiguity=defer automaticReservation=False recoveryMutation=False preferenceMutation=False");
    }
#endif

    // 処理条件 — Index-only startup: all canonical month bytes are SHA-256-checked before accepting an index; no
    // old month is deserialized into a long-lived object. Any mismatch returns to the complete canonical
    // loader (which is still the authoritative path).
    private static bool TryLoadVerifiedRecoveryManifest(ITvAirPluginRuntimeContext context)
    {
        try
        {
            var result = context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey);
            if (!result.Succeeded || result.Value?.Value is null) return false;
            var manifest = JsonSerializer.Deserialize<AIrhythmRecoveryLookupManifest>(result.Value.Value.ToString() ?? "", JsonOptions);
            if (manifest?.SchemaVersion != RecoveryLookupSchema || manifest.Entries is null || manifest.Months is null) return false;
            var allMonths = context.Storage.ListKeys(RecoveryAttemptStorageNamespace).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var expectedMonths = manifest.Months.OrderBy(x => x.Month, StringComparer.Ordinal).ToArray();
            if (allMonths.Length != expectedMonths.Length ||
                !allMonths.SequenceEqual(expectedMonths.Select(x => x.Month), StringComparer.Ordinal)) return false;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Identity) || !ids.Add(entry.Identity) ||
                    !allMonths.Contains(entry.Month, StringComparer.Ordinal)) return false;
            }
            if (manifest.Entries.Length != expectedMonths.Sum(x => x.RowCount)) return false;
            foreach (var month in expectedMonths)
            {
                if (month.RowCount < 0 || month.Sha256?.Length != 64 ||
                    manifest.Entries.Count(e => e.Month == month.Month) != month.RowCount) return false;
                var fetched = context.Storage.Get(RecoveryAttemptStorageNamespace, month.Month);
                if (!fetched.Succeeded || fetched.Value?.Value is null) return false;
                var raw = fetched.Value.Value.ToString() ?? "";
                var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
                if (!string.Equals(actual, month.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
                // 録画実績・復旧 — A fingerprint only authenticates the canonical bytes named by the manifest.  It does NOT
                // authenticate the manifest's own entry IDs. Check IDs against the authoritative month without retaining
                // the recording-attempt objects after startup.
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
                var canonicalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object ||
                        !row.TryGetProperty("identity", out var identityValue) ||
                        identityValue.ValueKind != JsonValueKind.String) return false;
                    var identity = identityValue.GetString();
                    if (string.IsNullOrWhiteSpace(identity) || !canonicalIds.Add(identity)) return false;
                }
                if (canonicalIds.Count != month.RowCount ||
                    manifest.Entries.Where(e => e.Month == month.Month)
                        .Any(e => !canonicalIds.Contains(e.Identity))) return false;
            }
            _verifiedRecoveryLookup = manifest.Entries;
            _recoveryLookupChecked = true;
            _recoveryLazyIndexed = true;
            _recoveryIndexedTotal = manifest.Entries.Length;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"RECOVERY_LAZY_STARTUP result=VERIFIED_INDEX_ONLY indexedAttempts={manifest.Entries.Length} fingerprintMonths={expectedMonths.Length} canonicalObjects=0 hash=SHA256 fallback=all_months_on_index_failure");
#endif
            return true;
        }
        catch (Exception) { return false; }
    }

    private static Dictionary<string, AIrhythmRecoveryAttempt> ReadRecoveryMonth(ITvAirPluginRuntimeContext context, string month)
    {
        var fetched = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
        if (!fetched.Succeeded || fetched.Value?.Value is null)
            throw new InvalidOperationException("Recovery month read failed");
        var rows = JsonSerializer.Deserialize<AIrhythmRecoveryAttempt[]>(fetched.Value.Value.ToString() ?? "", JsonOptions)
            ?? throw new InvalidOperationException("Recovery month invalid");
        var bucket = new Dictionary<string, AIrhythmRecoveryAttempt>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Identity) || !bucket.TryAdd(row.Identity, row))
                throw new InvalidOperationException("Recovery month contains invalid or duplicate identity");
        }
        return bucket;
    }

    private static TvAirRecordingHistoryDto FromRecoveryAttempt(AIrhythmRecoveryAttempt row)
        => new()
        {
            ReservationId = row.ReservationId, RecordingId = row.RecordingId,
            ServiceName = row.ServiceName,
            ProgramTitle = row.ProgramTitle,
            NetworkId = row.NetworkId, TransportStreamId = row.TransportStreamId,
            ServiceId = row.ServiceId, EventId = row.EventId,
            ScheduledStartTime = row.ScheduledStartTime,
            Start = row.Start, End = row.End,
            Result = row.Result, EndReason = row.EndReason, FileCreated = row.FileCreated,
            Genre = row.Genre,
            DropCount = row.DropCount, ErrorCount = row.ErrorCount,
            ScrambleCount = row.ScrambleCount,
            TargetServiceScrambleCount = row.TargetServiceScrambleCount,
            QualityDataAvailable = row.QualityDataAvailable,
            QualitySource = row.QualitySource,
            QualityCompleteness = row.QualityCompleteness,
            ResultFinalized = (row.ResultFinalized ?? true) && (row.Succeeded.HasValue
                || AIrhythmRecoveryEvidencePolicy.HasConcreteLegacyRecoveryEvidence(row.Result,
                    row.EndReason, row.FileCreated, row.QualityDataAvailable,
                    row.DropCount, row.ErrorCount, row.TargetServiceScrambleCount)),
            Succeeded = row.Succeeded ?? AIrhythmRecoveryEvidencePolicy.IsSuccessfulRecordingResult(row.Result)
        };

    private static AIrhythmRecoveryAttempt RefreshRecoveryAttempt(
        AIrhythmRecoveryAttempt saved, AIrhythmRecoveryAttempt current)
    {
        // A complete finalized update can correct an earlier failure; legacy unknown remains unknown.
        var savedQuality = FromRecoveryAttempt(saved);
        var newQuality = FromRecoveryAttempt(current);
        var incomingComplete = AIrhythmRecoveryEvidencePolicy.HasVerifiedCompleteQuality(newQuality);
        var upgradeQuality = current.QualityDataAvailable
            && (incomingComplete
                || !saved.QualityDataAvailable
                || (!AIrhythmRecoveryEvidencePolicy.HasAbnormalQuality(savedQuality)
                    && AIrhythmRecoveryEvidencePolicy.HasAbnormalQuality(newQuality)));
        var terminalCorrection = AIrhythmRecoveryEvidencePolicy.IsVerifiedClean(newQuality)
            || AIrhythmRecoveryEvidencePolicy.IsDefective(newQuality);
        return saved with
        {
            ArchiveOwned = saved.ArchiveOwned || current.ArchiveOwned,
            // A newer unknown or incomplete "success" must not erase a proven failure.
            Result = terminalCorrection && !string.IsNullOrWhiteSpace(current.Result) ? current.Result : saved.Result,
            EndReason = terminalCorrection && !string.IsNullOrWhiteSpace(current.EndReason)
                ? current.EndReason : saved.EndReason,
            FileCreated = terminalCorrection ? (current.FileCreated ?? saved.FileCreated) : saved.FileCreated,
            Succeeded = terminalCorrection ? (current.Succeeded ?? saved.Succeeded) : saved.Succeeded,
            ResultFinalized = current.ResultFinalized ?? saved.ResultFinalized,
            QualityDataAvailable = saved.QualityDataAvailable || current.QualityDataAvailable,
            DropCount = upgradeQuality ? current.DropCount : saved.DropCount,
            ErrorCount = upgradeQuality ? current.ErrorCount : saved.ErrorCount,
            ScrambleCount = upgradeQuality ? current.ScrambleCount : saved.ScrambleCount,
            TargetServiceScrambleCount = current.TargetServiceScrambleCount
                ?? saved.TargetServiceScrambleCount,
            QualityCompleteness = upgradeQuality ? current.QualityCompleteness : saved.QualityCompleteness,
            QualitySource = upgradeQuality ? current.QualitySource : saved.QualitySource,
            Genre = string.IsNullOrWhiteSpace(saved.Genre) ? current.Genre : saved.Genre,
            ReservationId = string.IsNullOrWhiteSpace(saved.ReservationId) ? current.ReservationId : saved.ReservationId,
            RecordingId = string.IsNullOrWhiteSpace(saved.RecordingId) ? current.RecordingId : saved.RecordingId
        };
    }

    // A projection belongs to an immutable array, never to an item count or a timestamp.
    // A correction creates a new array even when the number of recordings stays unchanged.
    private sealed class RecoveryFacts
    {
        internal readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase);
        internal readonly TvAirRecordingHistoryDto[] Clean;
        internal readonly TvAirRecordingHistoryDto[] Defective;
        internal readonly DateTimeOffset? Cutoff;

        internal RecoveryFacts(IEnumerable<TvAirRecordingHistoryDto> rows, DateTimeOffset? cutoff)
        {
            Cutoff = cutoff;
            var clean = new List<TvAirRecordingHistoryDto>();
            var defective = new List<TvAirRecordingHistoryDto>();
            foreach (var row in rows)
            {
                if (!row.ResultFinalized || (cutoff is not null && (row.ActualStart ?? row.Start) < cutoff.Value)) continue;
                var key = UsageRecordingIdentity(row);
                if (key.Length == 0 || !Keys.Add(key)) continue;
                if (AIrhythmRecoveryEvidencePolicy.IsVerifiedClean(row)) clean.Add(row);
                if (AIrhythmRecoveryEvidencePolicy.IsDefective(row)) defective.Add(row);
            }
            Clean = clean.ToArray();
            Defective = defective.ToArray();
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TvAirRecordingHistoryDto[], RecoveryFacts> RecoveryViews = new();

    private static RecoveryFacts RecoveryFactsFor(IReadOnlyList<TvAirRecordingHistoryDto> rows, DateTimeOffset? cutoff)
    {
        if (rows is TvAirRecordingHistoryDto[] array)
        {
            var cached = RecoveryViews.GetValue(array, values => new RecoveryFacts(values, cutoff));
            if (cached.Cutoff == cutoff) return cached;
        }
        return new RecoveryFacts(rows, cutoff);
    }

    private static TvAirRecordingHistoryDto[] VerifiedRecoveryCleanHistory(
        IReadOnlyList<TvAirRecordingHistoryDto> durableHistory,
        IReadOnlyList<TvAirRecordingHistoryDto> hostHistory, DateTimeOffset? resetCutoff)
    {
        var durable = RecoveryFactsFor(durableHistory, resetCutoff);
        HashSet<string>? seen = null;
        List<TvAirRecordingHistoryDto>? extra = null;
        foreach (var row in hostHistory)
        {
            if (!row.ResultFinalized || (resetCutoff is not null && (row.ActualStart ?? row.Start) < resetCutoff.Value)) continue;
            var key = UsageRecordingIdentity(row);
            if (key.Length == 0 || durable.Keys.Contains(key)
                || !(seen ??= new(StringComparer.OrdinalIgnoreCase)).Add(key)) continue;
            if (AIrhythmRecoveryEvidencePolicy.IsVerifiedClean(row)) (extra ??= new()).Add(row);
        }
        return extra is null ? durable.Clean : durable.Clean.Concat(extra).ToArray();
    }

    private static void MergeRecoveryAttempts(ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirRecordingHistoryDto> hostHistory,
        IReadOnlyList<TvAirRecordingHistoryDto>? durableHistory = null)
    {
        // If recording storage is unavailable, absence of a clean fact is not established.
        // Keep existing journal state and retry from finalized Host facts on the next snapshot.
        if (!EnsureRecordingFactsLoaded(context)) return;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var intakeOnly = durableHistory is null;
        var previouslyPersisted = 0;
#endif
        lock (Gate)
        {
            if (!_recoveryAttemptsLoaded)
            {
                // 保存・読込 — Mark loaded only after trying the entire namespace; errors must not silently replace persisted
                // journal records with an empty cache.
                try
                {
                    if (TryLoadVerifiedRecoveryManifest(context))
                    {
                        _recoveryAttemptsLoaded = true;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        previouslyPersisted = _recoveryIndexedTotal;
#endif
                    }
                    else
                    {
                    foreach (var month in context.Storage.ListKeys(RecoveryAttemptStorageNamespace))
                    {
                        var result = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
                        if (!result.Succeeded || result.Value is null)
                            throw new InvalidOperationException("Recovery journal read failed");
                        RecoveryMonthSourceRevisions.Add(month, result.Value.Revision);
                        var rows = JsonSerializer.Deserialize<AIrhythmRecoveryAttempt[]>(result.Value.Value?.ToString() ?? "", JsonOptions)
                            ?? throw new InvalidOperationException("Recovery journal invalid");
                        foreach (var row in rows)
                        {
                            if (string.IsNullOrWhiteSpace(row.Identity))
                                throw new InvalidOperationException("Recovery journal identity missing");
                            var rowMonth = row.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                            if (rowMonth != month)
                                throw new InvalidOperationException("Recovery journal row stored in wrong month");
                            var identity = CanonicalRecoveryAttemptIdentity(row);
                            var canonical = row.Identity == identity ? row : row with { Identity = identity };
                            // Host連携 — Never replace a historical attempt when an old Host ID happens to recur in another
                            // broadcast/month.
                            if (!RecoveryAttempts.TryAdd(identity, canonical))
                                throw new InvalidOperationException("Distinct recovery attempts share a canonical identity");
                            if (!RecoveryAttemptsByMonth.TryGetValue(rowMonth, out var bucket))
                                RecoveryAttemptsByMonth[rowMonth] = bucket = new Dictionary<string, AIrhythmRecoveryAttempt>(StringComparer.OrdinalIgnoreCase);
                            bucket.Add(identity, canonical);
                            if (row.Identity != identity)
                                _recoveryDirtyMonths.Add(rowMonth);
                        }
                    }
                    _recoveryAttemptsLoaded = true;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    previouslyPersisted = RecoveryAttempts.Count;
#endif
                    }
                }
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                catch (Exception ex)
                #else
                catch (Exception)
                #endif
                {
                    RecoveryAttempts.Clear();
                    RecoveryAttemptsByMonth.Clear();
                    RecoveryMonthSourceRevisions.Clear();
                    VerifiedLegacyRecoveryAliases.Clear();
                    _recoveryDirtyMonths.Clear();
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"RECOVERY_JOURNAL result=LOAD_ERROR type={ex.GetType().Name} action=skip_mutation");
                    #endif
                    return;
                }
            }
        }
        var updatedMonths = new HashSet<string>(StringComparer.Ordinal);
        lock (Gate) updatedMonths.UnionWith(_recoveryDirtyMonths);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var added = 0;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        // Per-programme evidence is emitted only for new defective attempts and
        // only AFTER the authoritative month has passed readback verification.
        var newlyAddedAttempts = new List<AIrhythmRecoveryAttempt>();
        var verifiedWriteMonths = new HashSet<string>(StringComparer.Ordinal);
#endif
        // 推薦・学習 — Durable success-quality facts and still-visible unsuccessful Host records. Never write
        // failed/cancelled attempts into positive preference evidence. Do not filter factual recovery by
        // reservation-origin eligibility: that restriction applies to learning, not to repair evidence.
        // Include clean finalized corrections ONLY to update an already persisted failed attempt.
        // A first-time clean result never creates a recovery attempt.
        var resetCutoff = GetDataResetCutoff(context);
        lock (Gate)
        {
            // Re-read the authoritative in-memory facts inside the mutation lock so a clean
            // recording committed during a concurrent Capture cannot be missed by journal intake.
            if (!_recordingFactsLoaded || RecordingFactsDirtyMonths.Count != 0) return;
            var currentRecordingFacts = FinalizedView();
            var recoveryResolution = new AIrhythmRecommendationEngine.RecoveryResolutionIndex(
                VerifiedRecoveryCleanHistory(currentRecordingFacts, hostHistory, resetCutoff));
            // Pending writes remain authoritative during the loop. The verified sidecar is stable under Gate.
            var indexedIdentities = _recoveryLazyIndexed
                ? _verifiedRecoveryLookup.Select(entry => entry.Identity).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;
            // Revisit every defect and every existing journal key (including later
            // clean corrections), without walking unrelated successful recordings.
            IEnumerable<TvAirRecordingHistoryDto> DurableCandidates()
            {
                if (durableHistory is null) yield break;
                var journalKeys = new HashSet<string>(RecoveryAttempts.Keys, StringComparer.OrdinalIgnoreCase);
                if (indexedIdentities is not null) journalKeys.UnionWith(indexedIdentities);
                foreach (var defect in RecoveryFactsFor(currentRecordingFacts, resetCutoff).Defective)
                {
                    journalKeys.Remove(UsageRecordingIdentity(defect));
                    yield return defect;
                }
                foreach (var key in journalKeys)
                    if (RecordingFacts.TryGetValue(key, out var fact) && fact.ResultFinalized)
                        yield return FromRecordingFact(fact);
            }
            // A committed archive delta is already represented by currentRecordingFacts.
            // Keep event-only intake and any genuinely missing Host rows.
            var persistedKeys = durableHistory is null ? null : RecoveryFactsFor(currentRecordingFacts, resetCutoff).Keys;
            var newHostRows = hostHistory.Where(x => x.ResultFinalized)
                .Where(x => persistedKeys is null || !persistedKeys.Contains(UsageRecordingIdentity(x)));
            foreach (var item in DurableCandidates().Concat(newHostRows))
            {
                if (string.IsNullOrWhiteSpace(item.ProgramTitle)
                    || (resetCutoff is not null && (item.ActualStart ?? item.Start) < resetCutoff.Value)) continue;
                var identity = UsageRecordingIdentity(item);
                if (string.IsNullOrWhiteSpace(identity)) continue;
                // A verified clean copy settles the content independent of recording order.
                // Existing historical attempts remain available for exact-occurrence corrections;
                // never add a new attempt for content already recorded cleanly.
                var needsRecovery = recoveryResolution.NeedsRecovery(item);
                if (!needsRecovery && !RecoveryAttempts.ContainsKey(identity)
                    && indexedIdentities?.Contains(identity) != true)
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    if (intakeOnly && AIrhythmRecoveryEvidencePolicy.IsDefective(item))
                        WriteDeveloperLog($"RECOVERY_JOURNAL_SKIP station={item.ServiceName} programme={item.ProgramTitle} scheduled={item.ScheduledStartTime:yyyy-MM-dd HH:mm} reason=verified_clean_content rawRecordingFact=preserved recoveryMutation=False");
#endif
                    continue;
                }
                var row = new AIrhythmRecoveryAttempt(identity, item.ServiceName ?? "", item.ProgramTitle ?? "",
                    item.NetworkId, item.TransportStreamId, item.ServiceId, item.EventId,
                    item.ScheduledStartTime, item.Start, item.End,
                    item.Result ?? "", item.EndReason ?? "", item.FileCreated,
                    item.DropCount, item.ErrorCount, item.ScrambleCount,
                    item.QualityDataAvailable, item.QualitySource ?? "",
                    item.Succeeded, item.ResultFinalized, item.QualityCompleteness ?? "", item.Genre ?? "",
                    item.ReservationId ?? "", item.RecordingId ?? "",
                    item.TargetServiceScrambleCount,
                    RecordingFacts.TryGetValue(identity, out var recorded) && recorded.ArchiveOwned);
                var rowMonth = row.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                if (_recoveryLazyIndexed && !RecoveryAttemptsByMonth.ContainsKey(rowMonth))
                {
                    try
                    {
                        var months = context.Storage.ListKeys(RecoveryAttemptStorageNamespace);
                        var historical = months.Contains(rowMonth, StringComparer.Ordinal)
                            ? ReadRecoveryMonth(context, rowMonth)
                            : new Dictionary<string, AIrhythmRecoveryAttempt>(StringComparer.OrdinalIgnoreCase);
                        var expected = _verifiedRecoveryLookup.Where(e => e.Month == rowMonth)
                            .Select(e => e.Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (historical.Count != expected.Count ||
                            historical.Keys.Any(id => !expected.Contains(id)) ||
                            historical.Values.Any(r => r.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture) != rowMonth))
                            throw new InvalidOperationException("Recovery write-month content differs from verified index");
                        RecoveryAttemptsByMonth[rowMonth] = historical;
                    }
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    catch (Exception ex)
                    #else
                    catch (Exception)
                    #endif
                    {
                        // 処理条件 — A failed read is NOT a dirty writable month. Retrying by writing an absent bucket would replace
                        // historical records with [].
                        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        WriteDeveloperLog($"RECOVERY_JOURNAL result=LOAD_ERROR month={rowMonth} type={ex.GetType().Name} action=skip_month_preserve_pending");
                        #endif
                        // 録画実績・復旧 — Continue processing other months and pending dirty writes. A read failure for one month must
                        // not discard unrelated recording facts.
                        continue;
                    }
                }
                if (!RecoveryAttemptsByMonth.TryGetValue(rowMonth, out var bucket))
                    RecoveryAttemptsByMonth[rowMonth] = bucket = new Dictionary<string, AIrhythmRecoveryAttempt>(StringComparer.OrdinalIgnoreCase);
                // Earlier journal entries may still have unscoped legacy IDs. Verify all occurrence
                // coordinates before treating the observation as an update.
                var existing = bucket.TryGetValue(identity, out var exact) ? exact
                    : bucket.Values.FirstOrDefault(old => IsSameRecoveryObservation(old, item)
                        || IsSameLegacyRecoveryAttempt(old, item));
                if (existing is not null)
                {
                    // Never update an earlier row with unrelated programme metadata.
                    if (!string.Equals((existing.ProgramTitle ?? string.Empty).Trim(),
                            (item.ProgramTitle ?? string.Empty).Trim(), StringComparison.Ordinal)
                        || existing.NetworkId != item.NetworkId
                        || existing.TransportStreamId != item.TransportStreamId
                        || existing.ServiceId != item.ServiceId
                        || existing.ScheduledStartTime != item.ScheduledStartTime
                        || existing.Start != item.Start)
                        continue;
                    var refreshed = RefreshRecoveryAttempt(existing, row);
                    if (refreshed != existing)
                    {
                        bucket[existing.Identity] = refreshed;
                        if (RecoveryAttempts.ContainsKey(existing.Identity))
                            RecoveryAttempts[existing.Identity] = refreshed;
                        updatedMonths.Add(rowMonth);
                    }
                    continue;
                }
                if (!needsRecovery) continue;
                RecoveryAttempts[identity] = row;
                bucket.Add(identity, row);
                updatedMonths.Add(rowMonth);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                added++;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                newlyAddedAttempts.Add(row);
#endif
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var verified = 0;
#endif
        foreach (var month in updatedMonths)
        {
            AIrhythmRecoveryAttempt[] rows;
            lock (Gate)
            {
                // 処理条件 — A retry must never synthesize an empty replacement for an unreadable month; only an explicitly
                // loaded bucket is writable.
                if (!RecoveryAttemptsByMonth.TryGetValue(month, out var bucket))
                {
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"RECOVERY_JOURNAL result=WRITE_DEFERRED month={month} reason=canonical_bucket_not_loaded action=preserve_original");
                    #endif
                    continue;
                }
                rows = bucket.Values.OrderBy(x => x.Start).ThenBy(x => x.Identity, StringComparer.Ordinal).ToArray();
            }
            try
            {
                var payload = JsonSerializer.Serialize(rows, JsonOptions);
                var alreadyCommitted = false;
                long? expectedCanonicalRevision = null;
                if (_recoveryLazyIndexed)
                {
                    var old = context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey);
                    var baseManifest = old.Succeeded && old.Value?.Value is not null
                        ? JsonSerializer.Deserialize<AIrhythmRecoveryLookupManifest>(old.Value.Value.ToString() ?? "", JsonOptions)
                        : null;
                    if (baseManifest?.SchemaVersion != RecoveryLookupSchema || baseManifest.Months is null)
                        throw new InvalidOperationException("Recovery prewrite manifest unreadable");
                    var oldFingerprint = baseManifest.Months.FirstOrDefault(x => x.Month == month);
                    var canonical = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
                    if (oldFingerprint is null)
                    {
                        if (context.Storage.Exists(RecoveryAttemptStorageNamespace, month))
                        {
                            // 処理条件 — A concurrent month must match our intended payload byte-for-byte.
                            if (!canonical.Succeeded || canonical.Value?.Value is null ||
                                !string.Equals(canonical.Value.Value.ToString(), payload, StringComparison.Ordinal))
                                throw new InvalidOperationException("Recovery prewrite unexpected existing month");
                            alreadyCommitted = true;
                        }
                    }
                    else
                    {
                        if (!canonical.Succeeded || canonical.Value?.Value is null)
                            throw new InvalidOperationException("Recovery prewrite canonical unreadable");
                        // 保存・読込 — Bind a read/modify/write to the storage revision. A checksum validated BEFORE Set alone cannot
                        // prevent a concurrent update.
                        expectedCanonicalRevision = canonical.Value.Revision;
                        var canonicalText = canonical.Value.Value.ToString() ?? "";
                        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalText)));
                        if (!string.Equals(canonicalHash, oldFingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            // 外部情報 — The previous pass may have committed this month before another month failed, leaving only the
                            // expendable manifest out of date. Never treat arbitrary external mutations as successful writes.
                            if (!string.Equals(canonicalText, payload, StringComparison.Ordinal))
                                throw new InvalidOperationException("Recovery prewrite canonical fingerprint changed");
                            alreadyCommitted = true;
                        }
                    }
                }
                if (!_recoveryLazyIndexed)
                {
                    if (RecoveryMonthSourceRevisions.TryGetValue(month, out var recordedRevision))
                    {
                        var currentMonth = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
                        if (!currentMonth.Succeeded || currentMonth.Value is null || currentMonth.Value.Revision != recordedRevision)
                            throw new InvalidOperationException("Recovery month changed since load");
                        expectedCanonicalRevision = recordedRevision;
                    }
                    else if (context.Storage.Exists(RecoveryAttemptStorageNamespace, month))
                        throw new InvalidOperationException("Unloaded recovery month cannot be overwritten");
                }
                if (!alreadyCommitted)
                {
                var written = context.Storage.Set(RecoveryAttemptStorageNamespace, month, payload, expectedRevision: expectedCanonicalRevision);
                if (!written.Succeeded) throw new InvalidOperationException("Recovery journal write failed");
// 保存・読込 — Persistence safety is a production invariant, not a Developer-only diagnostic. A successful
// Set without verified readback must never retire a dirty month or allow the lookup to claim that the
// write was committed.
                var checkedValue = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
                if (!checkedValue.Succeeded || checkedValue.Value is null ||
                    !string.Equals(checkedValue.Value.Value?.ToString(), payload, StringComparison.Ordinal))
                    throw new InvalidOperationException("Recovery journal readback mismatch");
                if (!_recoveryLazyIndexed)
                    RecoveryMonthSourceRevisions[month] = checkedValue.Value.Revision;
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                verified++;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                verifiedWriteMonths.Add(month);
#endif
                lock (Gate) _recoveryDirtyMonths.Remove(month);
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"RECOVERY_JOURNAL result=WRITE_ERROR month={month} type={ex.GetType().Name} action=keep_memory_retry_on_next_snapshot");
                #endif
                // 保存・読込 — Retain candidates in memory. Next snapshot retries this month.
                lock (Gate) _recoveryDirtyMonths.Add(month);
            }
        }
        // 外部情報 — Sidecar is diagnostic-only and expendable. Never delete or rewrite an original journal based on
        // a missing, damaged or obsolete lookup. Rebuild from authoritative month buckets. The sidecar must
        // never claim facts that failed to commit to the authoritative months.
        bool recoveryJournalClean;
        lock (Gate) recoveryJournalClean = _recoveryDirtyMonths.Count == 0;
        if (recoveryJournalClean && (!_recoveryLookupChecked || updatedMonths.Count != 0))
            VerifyRecoveryLookupSidecar(context, updatedMonths.Count != 0);
        if (_recoveryLazyIndexed && recoveryJournalClean && _recoveryLookupChecked)
        {
            lock (Gate)
            {
                // 作品識別 — The verified sidecar now contains every committed identity. Retire materialized month objects;
                // keep canonical bytes on disk.
                RecoveryAttemptsByMonth.Clear();
                RecoveryAttempts.Clear();
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        foreach (var row in newlyAddedAttempts)
        {
            var month = row.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            WriteDeveloperLog($"RECOVERY_JOURNAL_ENTRY station={row.ServiceName} programme={row.ProgramTitle} scheduled={row.ScheduledStartTime:yyyy-MM-dd HH:mm} result={(verifiedWriteMonths.Contains(month) ? "VERIFIED_MONTH_READBACK" : "PENDING_RETRY")} source=finalized_recording_quality automaticReservation=False preferenceMutation=False");
        }
        int total;
        lock (Gate) total = RecoveryJournalCount();
        if (previouslyPersisted > 0 || added > 0)
        {
        var identified = 0;
        var unidentified = 0;
        var distinctEpisodeKeys = new HashSet<string>(StringComparer.Ordinal);
        AIrhythmRecoveryAttempt[] recentSamples;
        lock (Gate)
        {
            // 処理条件 — Sample only a bounded number; never log or scan an ever-growing full journal for each rendered
            // page. This first-load audit is deliberately Developer-only.
            recentSamples = RecoveryAttempts.Values.OrderByDescending(x => x.Start).Take(6).ToArray();
        }
        foreach (var sample in recentSamples)
        {
            var safe = TryRecoveryEpisodeKey(sample.ProgramTitle, out var episodeKey);
            if (safe && distinctEpisodeKeys.Add(episodeKey)) identified++; else unidentified++;
            WriteDeveloperLog($"RECOVERY_JOURNAL_SAMPLE station={sample.ServiceName} programme={sample.ProgramTitle} scheduled={sample.ScheduledStartTime:yyyy-MM-dd HH:mm} episodeIdentity={(safe ? episodeKey : "unresolved")} drop={sample.DropCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} cc={sample.ErrorCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} action=observe_only");
        }
        WriteDeveloperLog($"RECOVERY_JOURNAL_MONTH_INDEX result=OBSERVED months={(_recoveryLazyIndexed ? _verifiedRecoveryLookup.Select(x => x.Month).Distinct(StringComparer.Ordinal).Count() : RecoveryAttemptsByMonth.Count)} attempts={total} writeSelection=changed_month_bucket_only initialLoad={(_recoveryLazyIndexed ? "verified_index_only" : "all_months_fallback")} memoryOptimization={(_recoveryLazyIndexed ? "canonical_objects_on_demand" : "partial")} diskSchema=unchanged");
        WriteDeveloperLog($"RECOVERY_JOURNAL result=OBSERVED total={total} loadedOnThisCapture={previouslyPersisted} added={added} changedMonths={updatedMonths.Count} verifiedMonths={verified} sampleEpisodeIdentified={identified} sampleUnresolvedOrDuplicate={unidentified} retention=indefinite match=diagnostic_only automaticReservation=False preferenceMutation=False");
        }
#endif
    }

    private static void VerifyRecoveryLookupSidecar(ITvAirPluginRuntimeContext context, bool journalMonthChanged)
    {
        AIrhythmRecoveryLookupEntry[] entries;
        lock (Gate)
        {
            if (!_recoveryAttemptsLoaded) return;
            var savedEntries = _recoveryLazyIndexed ? _verifiedRecoveryLookup : Array.Empty<AIrhythmRecoveryLookupEntry>();
            var changedKeys = RecoveryAttemptsByMonth.Keys.ToHashSet(StringComparer.Ordinal);
            entries = savedEntries.Where(e => !changedKeys.Contains(e.Month))
                .Concat(RecoveryAttemptsByMonth
                    .SelectMany(pair => pair.Value.Values.Select(row =>
                        new AIrhythmRecoveryLookupEntry(row.Identity, pair.Key,
                            TryRecoveryEpisodeKey(row.ProgramTitle, out var key) ? key : string.Empty,
                            row.ScheduledStartTime))))
                .OrderBy(row => row.Month, StringComparer.Ordinal)
                .ThenBy(row => row.Identity, StringComparer.Ordinal).ToArray();
        }
        // 外部情報 — Schema 3 rebuilds short episode keys and binds every monthly canonical payload to the expendable lookup. Checksum verification
        // is observational only: never repair or overwrite a source month. A future lazy loader must verify
        // these fingerprints before trusting index-only reads.
        AIrhythmRecoveryMonthFingerprint[] fingerprints;
        try
        {
            var monthGroups = entries.GroupBy(e => e.Month, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
            var priorManifestResult = _recoveryLazyIndexed
                ? context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey)
                : null;
            var priorFingerprints = _recoveryLazyIndexed && priorManifestResult?.Succeeded == true
                ? JsonSerializer.Deserialize<AIrhythmRecoveryLookupManifest>(priorManifestResult.Value?.Value?.ToString() ?? "", JsonOptions)?.Months ?? Array.Empty<AIrhythmRecoveryMonthFingerprint>()
                : Array.Empty<AIrhythmRecoveryMonthFingerprint>();
            var checkedMonths = new List<AIrhythmRecoveryMonthFingerprint>(monthGroups.Length);
            foreach (var group in monthGroups)
            {
                var fetched = context.Storage.Get(RecoveryAttemptStorageNamespace, group.Key);
                if (!fetched.Succeeded || fetched.Value?.Value is null)
                    throw new InvalidOperationException("Recovery original month unreadable for fingerprint");
                var raw = fetched.Value.Value.ToString() ?? string.Empty;
                // 処理条件 — Match the canonical on-disk IDs, not merely the index's count.
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
                if (_recoveryLazyIndexed && !RecoveryAttemptsByMonth.ContainsKey(group.Key))
                {
                    var prior = priorFingerprints.FirstOrDefault(x => x.Month == group.Key);
                    if (prior is null || prior.RowCount != group.Count() ||
                        !string.Equals(prior.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Untouched recovery month fingerprint mismatch");
                    checkedMonths.Add(new AIrhythmRecoveryMonthFingerprint(group.Key, group.Count(), digest));
                    continue;
                }
                var persisted = JsonSerializer.Deserialize<AIrhythmRecoveryAttempt[]>(raw, JsonOptions)
                    ?? throw new InvalidOperationException("Recovery original month invalid for fingerprint");
                var persistedIds = persisted.Select(r => r.Identity)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (persisted.Length != group.Count() || persistedIds.Count != group.Count() ||
                    group.Any(e => !persistedIds.Contains(e.Identity)))
                    throw new InvalidOperationException("Recovery month differs from sidecar identity set");
                checkedMonths.Add(new AIrhythmRecoveryMonthFingerprint(group.Key, persisted.Length, digest));
            }
            fingerprints = checkedMonths.ToArray();
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            lock (Gate) { _recoveryLookupChecked = false; }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"RECOVERY_LOOKUP_FINGERPRINT result=DEFERRED type={ex.GetType().Name} action=preserve_canonical");
            #endif
            return;
        }
        var expected = JsonSerializer.Serialize(new AIrhythmRecoveryLookupManifest(RecoveryLookupSchema, entries, fingerprints), JsonOptions);
        var status = "matched";
        try
        {
            var existing = context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey);
            if (existing.Succeeded && string.Equals(existing.Value?.Value?.ToString(), expected, StringComparison.Ordinal))
            {
                lock (Gate) { _verifiedRecoveryLookup = entries; _recoveryLookupChecked = true; _recoveryIndexedTotal = entries.Length; }
            }
            else
            {
                // 処理条件 — A read error is not a missing key: never overwrite a possibly intact sidecar.
                if (!existing.Succeeded && context.Storage.Exists(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey))
                    throw new InvalidOperationException("Lookup sidecar read failed");
                // 処理条件 — The sidecar is expendable but a stale rebuild must not overwrite a concurrent newer index.
                // Reuse the revision read immediately above. An absent key has no SDK-guaranteed create-if-absent
                // operation.
                var expectedLookupRevision = existing.Succeeded && existing.Value is not null
                    ? existing.Value.Revision : (long?)null;
                var written = context.Storage.Set(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey,
                    expected, expectedRevision: expectedLookupRevision);
                if (!written.Succeeded) throw new InvalidOperationException("Lookup sidecar revision conflict or write failed");
                var readback = context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey);
                if (!readback.Succeeded || !string.Equals(readback.Value?.Value?.ToString(), expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("Lookup sidecar readback failed");
                status = "rebuilt_verified";
                lock (Gate) { _verifiedRecoveryLookup = entries; _recoveryLookupChecked = true; _recoveryIndexedTotal = entries.Length; }
            }
        }
        catch (Exception ex)
        {
            status = "deferred_" + ex.GetType().Name;
            lock (Gate) { _recoveryLookupChecked = false; }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"RECOVERY_LOOKUP_FINGERPRINT result={(status == "matched" || status == "rebuilt_verified" ? "VERIFIED" : "DEFERRED")} months={fingerprints.Length} rows={fingerprints.Sum(x => x.RowCount)} hash=SHA256 canonicalMutation=False lazyLoad={_recoveryLazyIndexed}");
        WriteDeveloperLog($"RECOVERY_LOOKUP_SIDECAR result={status} schema={RecoveryLookupSchema} indexedAttempts={entries.Length} identified={entries.Count(x => x.EpisodeKey.Length != 0)} unresolved={entries.Count(x => x.EpisodeKey.Length == 0)} months={entries.Select(x => x.Month).Distinct(StringComparer.Ordinal).Count()} source=authoritative_recovery_months changedJournalMonth={journalMonthChanged} journalMutation=False reservationMutation=False lazyLoad={(_recoveryLazyIndexed ? "verified_index_only" : "fallback_all_months")} epgSelection=verified_sidecar_identity_or_full_fallback");
#endif
    }

    // All raw recording facts remain stored. Only recordings with confirmed eligible reservation
    // provenance may influence totals, dashboards, preference learning, recommendation or recovery.
    internal static bool IsAdmittedRecording(TvAirRecordingHistoryDto item)
    {
        lock (Gate)
            return RecordingFacts.TryGetValue(UsageRecordingIdentity(item), out var fact)
                && IsAdmittedRecordingFact(fact);
    }

    private static bool IsAdmittedRecordingFact(AIrhythmRecordingFact fact)
        => (fact.Succeeded ?? true) && IsUsefulHistory(FromRecordingFact(fact))
            && AIrhythmPreferenceOriginPolicy.AllowsRecordingPreference(
                fact.ReservationOriginKnown, fact.ReservationIntent, fact.ReservationSource);

    // The Host's reservation history is the only way to resolve a legacy fact that arrived
    // before this plugin tracked origin. An ID alone is insufficient: validate the occurrence.
    private static int ReconcileRecordingOrigins(
        ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirReservationDto> reservations)
    {
        lock (RecordingFactsPersistenceGate)
        {
            if (!EnsureRecordingFactsLoaded(context)) return 0;
            return ReconcileIndexedOrigins(context, reservations);
        }
    }

    private static int ReconcileIndexedOrigins(
        ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirReservationDto> reservations)
    {
        var byId = reservations.Where(x => !string.IsNullOrWhiteSpace(x.ReservationId))
            .GroupBy(x => x.ReservationId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.OrdinalIgnoreCase);
        var months = new HashSet<string>(StringComparer.Ordinal);
        var changed = 0;
        lock (Gate)
        {
            var inspect = new HashSet<string>(PendingOriginChecks, StringComparer.OrdinalIgnoreCase);
            foreach (var id in byId.Keys.Concat(RecoveryOriginsById.Keys))
                if (FactsByReservation.TryGetValue(id, out var matches)) inspect.UnionWith(matches);
            foreach (var key in inspect)
            {
                var pair = new KeyValuePair<string, AIrhythmRecordingFact>(key, RecordingFacts[key]);
                var fact = pair.Value;
                if (byId.TryGetValue(fact.ReservationId, out var candidates))
                {
                    var recording = FromRecordingFact(fact);
                    var origin = FindVerifiedRecordingOrigin(recording, candidates, fact.ReservationCreatedAt);
                    // A verified exclusion overrides stale previously admitted provenance.
                    if (origin is not null)
                    {
                        var source = AIrhythmPreferenceOriginPolicy.RecordingSource(recording, origin);
                        // A saved recovery origin remains authoritative after the Host's reservation history expires.
                        if (AIrhythmPreferenceOriginPolicy.IsRecoverySource(fact.ReservationSource))
                            source = fact.ReservationSource;
                        if (!fact.ReservationOriginKnown || fact.ReservationIntent != origin.Intent
                            || !string.Equals(fact.ReservationSource, source, StringComparison.OrdinalIgnoreCase)
                            || (fact.ReservationCreatedAt is null && origin.CreatedAt != default))
                            fact = fact with
                            {
                                ReservationOriginKnown = true,
                                ReservationIntent = origin.Intent,
                                ReservationSource = source,
                                ReservationCreatedAt = fact.ReservationCreatedAt ?? (origin.CreatedAt == default ? (DateTimeOffset?)null : origin.CreatedAt)
                            };
                    }
                }
                if (IsRecoveryReservation(FromRecordingFact(fact)))
                    fact = fact with { ReservationOriginKnown = true, ReservationSource = AIrhythmPreferenceOriginPolicy.RecoverySource };
                // Provenance is retained even when excluded. Removing the underlying historical fact
                // would irreversibly destroy evidence needed for later origin reconciliation and backup.
                // Only the admission projection and accounted receipt can change.
                if (!IsAdmittedRecordingFact(fact)
                    && _usageTotalsInitialized
                    && UsageCountedRecordingKeys.Remove(UsageRecordingLedgerKey(pair.Key)))
                {
                    _usageTotals = _usageTotals with
                    {
                        RecordingTotal = Math.Max(0L, _usageTotals.RecordingTotal - 1)
                    };
                    _usageRecordingLedgerRevision++;
                    _usageTotalsDirty = true;
                }
                if (fact != pair.Value)
                {
                    RecordingFacts[pair.Key] = fact;
                    _admittedView = _finalizedView = null;
                    months.Add(RecordingFactMonthKey(fact));
                    _recordingFactsGeneration++;
                    changed++;
                }
            }
            PendingOriginChecks.Clear();
        }
        PersistRecordingFactChunks(context, months);
        bool usageChanged;
        lock (Gate) usageChanged = _usageTotalsDirty;
        if (usageChanged) PersistUsageCounterState(context);
        return changed;
    }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
    private static IReadOnlyList<TvAirRecordingHistoryDto> SelectAdmittedHostHistory(
        IReadOnlyList<TvAirRecordingHistoryDto> history,
        IReadOnlyList<TvAirReservationDto> origins)
    {
        var byId = origins.Where(x => !string.IsNullOrWhiteSpace(x.ReservationId))
            .GroupBy(x => x.ReservationId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.OrdinalIgnoreCase);
        var admitted = new List<TvAirRecordingHistoryDto>(history.Count);
        foreach (var recording in history)
        {
            TvAirReservationDto? origin = null;
            if (!string.IsNullOrWhiteSpace(recording.ReservationId)
                && byId.TryGetValue(recording.ReservationId, out var matches))
                origin = FindVerifiedRecordingOrigin(recording, matches);
            if (origin is not null)
            {
                if (AIrhythmPreferenceOriginPolicy.AllowsReservation(origin)) admitted.Add(recording);
            }
            else if (IsAdmittedRecording(recording))
                admitted.Add(recording);
        }
        return admitted;
    }
#endif

    private static int MergeFinalizedRecordingFacts(
        ITvAirPluginRuntimeContext context,
        IEnumerable<TvAirRecordingHistoryDto> source,
        IReadOnlyList<TvAirReservationDto>? reservationRecords = null)
    {
        lock (RecordingFactsPersistenceGate)
        {
            if (!EnsureRecordingFactsLoaded(context)) return 0;
            return MergeRecordingRows(context, source, reservationRecords);
        }
    }

    private static int MergeRecordingRows(ITvAirPluginRuntimeContext context,
        IEnumerable<TvAirRecordingHistoryDto> source, IReadOnlyList<TvAirReservationDto>? reservationRecords, bool archive = false)
    {
        var resetCutoff = GetDataResetCutoff(context);
        // Resolve original service and occurrence before attaching provenance; a reused ID is not proof.
        var reservationsById = (reservationRecords ?? Array.Empty<TvAirReservationDto>())
            .Where(x => !string.IsNullOrWhiteSpace(x.ReservationId))
            .GroupBy(x => x.ReservationId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.OrdinalIgnoreCase);
        var changedMonths = new HashSet<string>(StringComparer.Ordinal);
        var changed = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var metadataConflicts = 0;
        AIrhythmRecordingFact? firstProtectedFact = null;
        AIrhythmRecordingFact? firstRejectedFact = null;
#endif
        lock (Gate)
        {
            foreach (var item in source)
            {
                if (!item.ResultFinalized || (!archive && string.IsNullOrWhiteSpace(item.ProgramTitle)))
                    continue;
                if (resetCutoff is not null && (item.ActualStart ?? item.Start) < resetCutoff.Value)
                    continue;
                TvAirReservationDto? matchingReservation = null;
                if (!string.IsNullOrWhiteSpace(item.ReservationId)
                    && reservationsById.TryGetValue(item.ReservationId, out var candidates))
                    matchingReservation = FindVerifiedRecordingOrigin(item, candidates,
                        RecordingFacts.GetValueOrDefault(UsageRecordingIdentity(item))?.ReservationCreatedAt);
                // Preserve raw verified/excluded and unresolved recording facts without teaching from them.
                // The common admission gate alone owns all productive snapshots and aggregates.
                var fact = ToRecordingFact(item, matchingReservation);
                if (archive) fact = fact with { ArchiveOwned = true };
                if (fact.Identity.Length == 0)
                    continue;
                RecordingFacts.TryGetValue(fact.Identity, out var existing);
                if (existing is not null)
                {
                    if (archive && string.Equals(existing.ReservationId, fact.ReservationId, StringComparison.Ordinal)
                        && existing.ScheduledStartTime == fact.ScheduledStartTime)
                    {
                        if (string.IsNullOrWhiteSpace(fact.ProgramTitle))
                            fact = fact with { ProgramTitle = existing.ProgramTitle };
                        if (RecordingFactMonthKey(fact) == RecordingFactMonthKey(existing)
                            && fact.ProgramTitle == existing.ProgramTitle)
                        {
                            // Null means the Host has no saved details. Keep the verified
                            // local source rather than replacing it with today's EPG.
                            if (existing.Archive is not null && fact.Summary is null
                                && fact.Detail is null && fact.ExtendedItems is null)
                                fact = fact with { Archive = existing.Archive };
                            else if (existing.Archive is null)
                                fact = fact with { Summary = fact.Summary ?? existing.Summary,
                                    Detail = fact.Detail ?? existing.Detail, ExtendedItems = fact.ExtendedItems ?? existing.ExtendedItems };
                        }
                        // The ledger owns terminal fields; retain verified local provenance
                        // for this occurrence even after the reservation window expires.
                        if (fact.ReservationCreatedAt is null && existing.ReservationCreatedAt is not null)
                            fact = fact with { ReservationCreatedAt = existing.ReservationCreatedAt };
                        if (!fact.ReservationOriginKnown && existing.ReservationOriginKnown)
                            fact = fact with { ReservationOriginKnown = true, ReservationIntent = existing.ReservationIntent,
                                ReservationSource = existing.ReservationSource, ReservationCreatedAt = existing.ReservationCreatedAt };
                    }
                    else if (HasRecordingFactMetadataConflict(existing, fact))
                    {
                        // 録画実績・復旧 — Never import an apparently unrelated programme into the month, quality history or
                        // recommendation evidence.
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        metadataConflicts++;
                        firstProtectedFact ??= existing;
                        firstRejectedFact ??= fact;
#endif
                        continue;
                    }
                    else fact = MergeRecordingFactMetadata(existing, fact);
                }
                if (existing == fact)
                    continue;
                if (existing is not null)
                    changedMonths.Add(RecordingFactMonthKey(existing));
                RecordingFacts[fact.Identity] = fact;
                IndexFact(fact, existing);
                _recordingFactsGeneration++;
                changedMonths.Add(RecordingFactMonthKey(fact));
                changed++;
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        if (metadataConflicts > 0 && firstProtectedFact is not null && firstRejectedFact is not null)
            WriteDeveloperLog($"RECORDING_FACT_METADATA_CONFLICT result=PROTECTED count={metadataConflicts} savedStation={firstProtectedFact.ServiceName} savedProgramme={firstProtectedFact.ProgramTitle} incomingStation={firstRejectedFact.ServiceName} incomingProgramme={firstRejectedFact.ProgramTitle} scheduled={firstProtectedFact.ScheduledStartTime:yyyy-MM-dd HH:mm} storageMutation=blocked recommendationMutation=blocked policy=preserve_first_persisted_fact");
#endif
        PersistRecordingFactChunks(context, changedMonths);
        return changed;
    }

    internal static bool TryGetRecordedPreferenceOrigin(
        TvAirRecordingHistoryDto recording, out TvAirReservationIntent intent, out string source)
    {
        intent = TvAirReservationIntent.Unspecified;
        source = string.Empty;
        lock (Gate)
        {
            if (!RecordingFacts.TryGetValue(UsageRecordingIdentity(recording), out var fact)
                || !fact.ReservationOriginKnown)
                return false;
            intent = fact.ReservationIntent;
            source = fact.ReservationSource;
            return true;
        }
    }

    private static IReadOnlyList<TvAirRecordingHistoryDto> GetAllFactualRecordingHistory(
        ITvAirPluginRuntimeContext context)
    {
        if (!EnsureRecordingFactsLoaded(context)) return Array.Empty<TvAirRecordingHistoryDto>();
        lock (Gate)
            return FinalizedView();
    }

    private static HashSet<string> RecoveryEpisodeCoverage(IReadOnlyList<TvAirProgramEventDto> future)
    {
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var programme in future)
        {
            if (TryRecoveryEpisodeKey(programme.Title, out var key))
                numbers.Add(key[(key.LastIndexOf('#') + 1)..]);
            if (TryRecoveryMultiEpisodeRange(programme.Title, out _, out var first, out var last))
                for (int n = first; n <= last; n++) numbers.Add(n.ToString(CultureInfo.InvariantCulture));
        }
        return numbers;
    }

    // Journal rows are retained independently of positive learning. Read only relevant months from
    // the verified index, using episode NUMBER as a coarse filter; the canonical full-content
    // identity in Discovery is still the authority. Unnumbered films and standalone rows must also be considered.
    private static IReadOnlyList<TvAirRecordingHistoryDto> GetPersistedRecoveryHistory(
        ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirProgramEventDto> future)
    {
        AIrhythmRecoveryAttempt[] pending;
        AIrhythmRecoveryLookupEntry[] indexed;
        bool ready, lazy;
        lock (Gate)
        {
            ready = _recoveryAttemptsLoaded;
            lazy = _recoveryLazyIndexed;
            pending = RecoveryAttempts.Values.ToArray();
            indexed = _verifiedRecoveryLookup.ToArray();
        }
        if (!ready) return Array.Empty<TvAirRecordingHistoryDto>();
        var rows = new Dictionary<string, AIrhythmRecoveryAttempt>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in pending) rows[row.Identity] = row;
        if (lazy)
        {
            var numbers = RecoveryEpisodeCoverage(future);
            var months = indexed.Where(e => e.EpisodeKey.Length == 0
                    || (e.EpisodeKey.LastIndexOf('#') is var separator && separator >= 0
                        && numbers.Contains(e.EpisodeKey[(separator + 1)..])))
                .Select(e => e.Month).Distinct(StringComparer.Ordinal).ToArray();
            try
            {
                // The sidecar was verified against every authoritative monthly SHA256 at load.
                // Any subsequent source-month change aborts this projection rather than display partial facts.
                var manifestEntry = context.Storage.Get(RecoveryLookupStorageNamespace, RecoveryLookupStorageKey);
                if (!manifestEntry.Succeeded || manifestEntry.Value?.Value is null)
                    return Array.Empty<TvAirRecordingHistoryDto>();
                var manifest = JsonSerializer.Deserialize<AIrhythmRecoveryLookupManifest>(
                    manifestEntry.Value.Value.ToString() ?? "", JsonOptions);
                if (manifest?.SchemaVersion != RecoveryLookupSchema || manifest.Months is null)
                    return Array.Empty<TvAirRecordingHistoryDto>();
                var byMonth = manifest.Months.ToDictionary(x => x.Month, StringComparer.Ordinal);
                foreach (var month in months)
                {
                    if (!byMonth.TryGetValue(month, out var evidence)) return Array.Empty<TvAirRecordingHistoryDto>();
                    var actual = context.Storage.Get(RecoveryAttemptStorageNamespace, month);
                    if (evidence is null || !actual.Succeeded || actual.Value?.Value is null)
                        return Array.Empty<TvAirRecordingHistoryDto>();
                    var json = actual.Value.Value.ToString() ?? string.Empty;
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
                    if (!string.Equals(hash, evidence.Sha256, StringComparison.OrdinalIgnoreCase))
                        return Array.Empty<TvAirRecordingHistoryDto>();
                    var bucket = JsonSerializer.Deserialize<AIrhythmRecoveryAttempt[]>(json, JsonOptions)
                        ?? throw new InvalidOperationException("Recovery journal month invalid");
                    if (bucket.Length != evidence.RowCount) return Array.Empty<TvAirRecordingHistoryDto>();
                    foreach (var row in bucket)
                    {
                        if (string.IsNullOrWhiteSpace(row.Identity)) return Array.Empty<TvAirRecordingHistoryDto>();
                        if (!rows.ContainsKey(row.Identity)) rows.Add(row.Identity, row);
                    }
                }
            }
            catch (Exception) { return Array.Empty<TvAirRecordingHistoryDto>(); }
        }
        var cutoff = GetDataResetCutoff(context);
        lock (Gate)
            return rows.Values.Where(x => !x.ArchiveOwned || RecordingFacts.ContainsKey(CanonicalRecoveryAttemptIdentity(x)))
            .Where(x => cutoff is null || x.Start >= cutoff.Value)
            .Select(FromRecoveryAttempt).Where(AIrhythmRecoveryEvidencePolicy.IsDefective)
            .ToArray();
    }

    private static IReadOnlyList<TvAirRecordingHistoryDto> GetRecordingFactHistory(
        ITvAirPluginRuntimeContext context,
        IEnumerable<TvAirRecordingHistoryDto> hostHistory,
        IReadOnlyList<TvAirReservationDto> reservationRecords,
        out int seeded)
    {
        // The verified archive transaction has already projected this delta.
        seeded = hostHistory.Count();
        ReconcileRecordingOrigins(context, reservationRecords);
        bool loaded;
        TvAirRecordingHistoryDto[] facts;
        lock (Gate)
        {
            loaded = _recordingFactsLoaded;
            facts = loaded ? (_admittedView ??= RecordingFacts.Values.Where(IsAdmittedRecordingFact)
                .Select(FromRecordingFact).OrderByDescending(x => x.ActualStart ?? x.Start).ToArray())
                : Array.Empty<TvAirRecordingHistoryDto>();
        }
        if (loaded)
        {
            // 録画実績・復旧 — Retry an incomplete save even when no new recording facts have arrived.
            PersistRecordingFactChunks(context, Array.Empty<string>());
            ReconcileFinalizedRecordingUsage(context, facts, "history_snapshot");
            return facts;
        }
        // A failed persistent read must not turn unknown Host history into preference evidence.
        return Array.Empty<TvAirRecordingHistoryDto>();
    }

    private static void RemoveRetiredCalibration(ITvAirPluginRuntimeContext context)
    {
        try
        {
            if (context.Storage.Exists(LearnedUserModelStorageNamespace, RetiredCalibrationStorageKey)
                && !context.Storage.Delete(LearnedUserModelStorageNamespace, RetiredCalibrationStorageKey, expectedRevision: null).Succeeded)
                throw new InvalidOperationException("Retired diagnostic storage could not be removed");
        }
        catch (Exception ex) { ReportFailure(context, "retiredCalibrationCleanup", ex); }
    }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
    private static void ObserveEvidenceCalibrationFromRuntimeEvent(ITvAirPluginRuntimeContext context,
        string eventType, PluginEventEnvelope envelope, TvAirReservationDto? resolvedAddedReservation)
    {
        if (!string.Equals(eventType, "ReservationAdded", StringComparison.OrdinalIgnoreCase)) return;
        var reservation = resolvedAddedReservation;
        if (reservation is null || string.IsNullOrWhiteSpace(reservation.ReservationId)
            || !AIrhythmPreferenceOriginPolicy.AllowsReservation(reservation)) return;
        if (!AIrhythmRecommendationEngine.TryGetPreChoiceCalibrationCandidate(reservation, out var candidate)) return;
        var groups = candidate.Groups;
        WriteDeveloperLog($"EVIDENCE_CALIBRATION_SAMPLE result=OBSERVED candidates={candidate.CandidateCount} selectedStrength=[identity:{groups.IdentityStrength:0.000},content:{groups.ContentStrength:0.000},context:{groups.ContextStrength:0.000},explicit:{groups.ExplicitStrength:0.000}] targetLeakagePrevented=prechoice_score_cache nonSelectionNegative=False scoreMutation=False persistence=none");
    }
#endif

}
