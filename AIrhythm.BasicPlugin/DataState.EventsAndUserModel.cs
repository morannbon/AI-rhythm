namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    private const string RecoveryOriginStorageNamespace = "recoveryReservationOrigins";
    private static readonly object ReservationCommandGate = new();
    private static readonly Dictionary<string, AIrhythmRecoveryReservationOrigin> RecoveryOrigins = new(StringComparer.Ordinal);
    private static readonly HashSet<string> RecoveryOriginsDirty = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<AIrhythmRecoveryReservationOrigin>> RecoveryOriginsById = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<AIrhythmEventIdentity, List<AIrhythmRecoveryReservationOrigin>> PendingRecoveryOrigins = new();

    // The storage receipt is written before Add can publish ReservationAdded. The
    // confirmed Host ID is then attached without changing the original occurrence.
    private static void ReindexRecoveryOrigins()
    {
        RecoveryOriginsById.Clear();
        PendingRecoveryOrigins.Clear();
        foreach (var origin in RecoveryOrigins.Values)
        {
            if (origin.ReservationId.Length > 0)
            {
                if (!RecoveryOriginsById.TryGetValue(origin.ReservationId, out var rows))
                    RecoveryOriginsById[origin.ReservationId] = rows = new();
                rows.Add(origin);
            }
            else
            {
                if (!PendingRecoveryOrigins.TryGetValue(origin.Event, out var rows))
                    PendingRecoveryOrigins[origin.Event] = rows = new();
                rows.Add(origin);
            }
        }
    }

    private static AIrhythmRecoveryReservationOrigin ParseRecoveryOrigin(string json)
    {
        var origin = JsonSerializer.Deserialize<AIrhythmRecoveryReservationOrigin>(json, JsonOptions);
        if (origin is null || origin.Event is null || origin.ReservationId is null
            || origin.RequestedAt == default || origin.Event.Start == default
            || origin.Event.NetworkId <= 0 || origin.Event.TransportStreamId <= 0
            || origin.Event.ServiceId <= 0 || origin.Event.EventNumber <= 0)
            throw new InvalidOperationException("Invalid recovery reservation origin");
        return origin;
    }

    private static void LoadRecoveryOrigins(ITvAirPluginRuntimeContext context)
    {
        var loaded = new Dictionary<string, AIrhythmRecoveryReservationOrigin>(StringComparer.Ordinal);
        foreach (var key in context.Storage.ListKeys(RecoveryOriginStorageNamespace))
        {
            var stored = context.Storage.Get(RecoveryOriginStorageNamespace, key);
            if (!stored.Succeeded || stored.Value?.Value?.ToString() is not string json)
                throw new InvalidOperationException("Recovery reservation origin unavailable");
            loaded.Add(key, ParseRecoveryOrigin(json));
        }
        lock (Gate)
        {
            RecoveryOrigins.Clear();
            RecoveryOriginsDirty.Clear();
            foreach (var pair in loaded) RecoveryOrigins.Add(pair.Key, pair.Value);
            ReindexRecoveryOrigins();
        }
    }

    internal static bool IsRecoveryReservation(TvAirReservationDto reservation)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(reservation.ReservationId)
                && RecoveryOriginsById.TryGetValue(reservation.ReservationId, out var confirmed)
                && confirmed.Any(x => x.Matches(reservation))) return true;
            var occurrence = new AIrhythmEventIdentity(reservation.NetworkId, reservation.TransportStreamId,
                reservation.ServiceId, reservation.EventNumber, reservation.ScheduledStart ?? reservation.Start);
            return PendingRecoveryOrigins.TryGetValue(occurrence, out var pending)
                && pending.Any(x => x.Matches(reservation));
        }
    }

    private static bool IsPendingRecoveryReservationEvent(TvAirReservationDto reservation)
    {
        var occurrence = new AIrhythmEventIdentity(reservation.NetworkId, reservation.TransportStreamId,
            reservation.ServiceId, reservation.EventNumber, reservation.ScheduledStart ?? reservation.Start);
        lock (Gate)
            return PendingRecoveryOrigins.TryGetValue(occurrence, out var pending)
                && pending.Any(x => DateTimeOffset.Now <= x.RequestedAt.AddMinutes(5));
    }

    internal static bool IsRecoveryReservation(TvAirRecordingHistoryDto recording)
    {
        lock (Gate)
            return !string.IsNullOrWhiteSpace(recording.ReservationId)
                && RecoveryOriginsById.TryGetValue(recording.ReservationId, out var confirmed)
                && confirmed.Any(x => x.Matches(recording));
    }

    private static bool SaveRecoveryOrigin(ITvAirPluginRuntimeContext context, string key, AIrhythmRecoveryReservationOrigin origin)
    {
        var result = context.Storage.Set(RecoveryOriginStorageNamespace, key,
            JsonSerializer.Serialize(origin, JsonOptions), expectedRevision: null);
        if (!result.Succeeded) return false;
        lock (Gate)
        {
            if (!ReferenceEquals(_runtimeContext, context)) return false;
            RecoveryOrigins[key] = origin;
            ReindexRecoveryOrigins();
        }
        return true;
    }

    private static void ConfirmRecoveryOrigin(ITvAirPluginRuntimeContext context, string key, AIrhythmRecoveryReservationOrigin origin)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_runtimeContext, context)
                || !RecoveryOrigins.TryGetValue(key, out var current)
                || current.Event != origin.Event || current.RequestedAt != origin.RequestedAt
                || (current.ReservationId.Length > 0 && !string.Equals(current.ReservationId, origin.ReservationId, StringComparison.OrdinalIgnoreCase))) return;
            RecoveryOrigins[key] = origin;
            RecoveryOriginsDirty.Add(key);
            ReindexRecoveryOrigins();
        }
        FlushRecoveryOriginConfirmations(context);
    }

    private static bool FlushRecoveryOriginConfirmations(ITvAirPluginRuntimeContext context)
    {
        KeyValuePair<string, AIrhythmRecoveryReservationOrigin>[] dirty;
        lock (Gate)
        {
            if (!ReferenceEquals(_runtimeContext, context)) return false;
            dirty = RecoveryOriginsDirty.Select(key => KeyValuePair.Create(key, RecoveryOrigins[key])).ToArray();
        }
        foreach (var pair in dirty)
        {
            try
            {
                if (!context.Storage.Set(RecoveryOriginStorageNamespace, pair.Key,
                        JsonSerializer.Serialize(pair.Value, JsonOptions), expectedRevision: null).Succeeded)
                    continue;
                lock (Gate)
                    if (ReferenceEquals(_runtimeContext, context)
                        && RecoveryOrigins.TryGetValue(pair.Key, out var current) && current == pair.Value)
                        RecoveryOriginsDirty.Remove(pair.Key);
            }
            catch (Exception ex) { ReportFailure(context, "recoveryOriginConfirmation", ex); }
        }
        lock (Gate) return RecoveryOriginsDirty.Count == 0;
    }

    private static void RemoveRecoveryOrigin(ITvAirPluginRuntimeContext context, string key)
    {
        if (!context.Storage.Delete(RecoveryOriginStorageNamespace, key, expectedRevision: null).Succeeded)
            return; // retain the pending receipt if storage cannot confirm deletion
        lock (Gate)
        {
            RecoveryOrigins.Remove(key);
            RecoveryOriginsDirty.Remove(key);
            ReindexRecoveryOrigins();
        }
    }

    // Recover a durable pre-Add receipt after an interrupted confirmation. Only a
    // unique Host row with matching ownership, creation time and occurrence can bind it.
    private static void ConfirmPendingRecoveryOrigins(ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirReservationDto> reservations)
    {
        KeyValuePair<string, AIrhythmRecoveryReservationOrigin>[] pending;
        lock (Gate)
        {
            if (PendingRecoveryOrigins.Count == 0) return;
            pending = RecoveryOrigins.Where(x => x.Value.ReservationId.Length == 0
                && DateTimeOffset.Now > x.Value.RequestedAt.AddMinutes(5)).ToArray();
        }
        if (pending.Length == 0) return;
        foreach (var pair in pending)
        {
            var matches = reservations.Where(pair.Value.Matches)
                .Where(x => !string.IsNullOrWhiteSpace(x.ReservationId))
                .GroupBy(x => x.ReservationId, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (matches.Length != 1) continue;
            try { ConfirmRecoveryOrigin(context, pair.Key, pair.Value with { ReservationId = matches[0].Key }); }
            catch (Exception ex) { ReportFailure(context, "recoveryOriginConfirmation", ex); }
        }
    }

    private static IReadOnlyList<TvAirReservationDto> ReadReservationOrigins(
        ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirReservationDto> current)
    {
        IReadOnlyList<TvAirReservationDto> prior;
        bool loaded;
        lock (Gate)
        {
            loaded = _verifiedReservationHistoryLoaded;
            prior = _verifiedReservationHistory;
        }
        if (!loaded)
        {
            try
            {
                var fetched = new[] { "Completed", "Failed" }.SelectMany(status =>
                    context.Reservations.ListHistory(new TvAirReservationHistoryQueryDto
                    { IncludeSystemEntries = false, Limit = 10000, Status = status })).ToArray();
                lock (Gate)
                {
                    if (ReferenceEquals(_runtimeContext, context))
                    {
                        _verifiedReservationHistory = fetched.Where(x => IsExistingReservation(x)
                            && (string.Equals(x.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(x.Status, "Failed", StringComparison.OrdinalIgnoreCase))).ToArray();
                        _verifiedReservationHistoryLoaded = true;
                        prior = _verifiedReservationHistory;
                    }
                }
            }
            catch
            {
                // An unreadable origin never turns an unidentified recording into admissible evidence.
            }
        }
        var origins = current.Where(IsExistingReservation).Concat(prior).ToArray();
        FlushRecoveryOriginConfirmations(context);
        ConfirmPendingRecoveryOrigins(context, origins);
        return origins;
    }

    private static TvAirReservationDto? ResolveAddedReservation(ITvAirPluginRuntimeContext context, PluginEventEnvelope envelope)
    {
        var entityId = envelope.EntityId?.Trim() ?? string.Empty;
        var matchedReservation = envelope.Payload as TvAirReservationDto;
        try
        {
            var directId = matchedReservation?.ReservationId;
            if (string.IsNullOrWhiteSpace(directId))
                directId = entityId.StartsWith("reservation:", StringComparison.OrdinalIgnoreCase)
                    ? entityId["reservation:".Length..] : entityId;
            if (!string.IsNullOrWhiteSpace(directId))
            {
                var direct = context.Reservations.Get(directId);
                if (direct is not null) return direct;
            }
            var userReservations = context.Reservations.List(new TvAirReservationQueryDto { IncludeSystemEntries = false });
            if (matchedReservation is null || !userReservations.Any(x => string.Equals(x.ReservationId, matchedReservation.ReservationId, StringComparison.OrdinalIgnoreCase)))
            {
                matchedReservation = userReservations.FirstOrDefault(x =>
                    string.Equals(x.ReservationId, entityId, StringComparison.OrdinalIgnoreCase)
                    || (entityId.Length > 0 && entityId.EndsWith($":{x.ReservationId}", StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch { return null; }
        return matchedReservation;
    }

    private static bool FinalizedRecordingMatchesEntity(TvAirRecordingHistoryDto item, string entity, bool allowReservationFallback = true)
    {
        if (!item.ResultFinalized || string.IsNullOrWhiteSpace(item.ProgramTitle) || string.IsNullOrWhiteSpace(entity))
            return false;
        var colon = entity.IndexOf(':');
        var kind = colon < 0 ? string.Empty : entity[..colon];
        var id = colon < 0 ? entity : entity[(colon + 1)..];
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (string.Equals(item.RecordingId, id, StringComparison.OrdinalIgnoreCase)) return true;
        return allowReservationFallback && (string.IsNullOrWhiteSpace(kind)
            || string.Equals(kind, "reservation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "recording", StringComparison.OrdinalIgnoreCase))
            && string.Equals(item.ReservationId, id, StringComparison.OrdinalIgnoreCase);
    }

    private static TvAirRecordingHistoryDto? FindFinalizedEventRecording(
        IEnumerable<TvAirRecordingHistoryDto> history, string entity, DateTimeOffset occurredAt)
    {
        if (string.IsNullOrWhiteSpace(entity)) return null;
        var candidates = history.Where(item => FinalizedRecordingMatchesEntity(item, entity))
            .OrderBy(item => Math.Abs(((item.ActualEnd ?? item.End) - occurredAt).TotalSeconds))
            .ToArray();
        if (candidates.Length == 0) return null;
        // 録画実績・復旧 — The matcher first checks the exact Host recording ID. Reservation-ID fallback is limited to
        // a finalized history row near the notification time; a file-identity notification does not
        // automatically become a history identity.
        var suffix = entity.Contains(':') ? entity[(entity.IndexOf(':') + 1)..] : entity;
        return candidates.FirstOrDefault(item => string.Equals(item.RecordingId, suffix, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(item => Math.Abs(((item.ActualEnd ?? item.End) - occurredAt).TotalMinutes) <= 30);
    }

    // 録画実績・累計 — 同じHost確定済み録画は通知経由でも履歴経由でも一度だけ加算する。
    // 長期経過・再起動・再表示に耐えるよう、全計上済み識別子を累計と同じ保存値に保持する。
    private static string UsageRecordingLedgerKey(string recordingIdentity)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recordingIdentity)));

    private static void ReconcileAdmittedReservationUsage(ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirReservationDto> current, IReadOnlyList<TvAirRecordingHistoryDto> recorded)
    {
        EnsureUsageTotalsInitialized(context);
        lock (Gate)
        {
            if (!_usageTotalsInitialized || !ReferenceEquals(_runtimeContext, context)) return;
            var cutoff = _usageRecordingAccountingStart;
            var count = CurrentBookingEvidence(current.Where(x => x.CreatedAt >= cutoff).ToArray(),
                recorded.Where(x => (x.ActualStart ?? x.Start) >= cutoff).ToArray())
                .Select(x => x.Key).Distinct(StringComparer.Ordinal).LongCount();
            if (_usageTotals.ReservationTotal == count) return;
            _usageTotals = _usageTotals with { ReservationTotal = count };
        }
    }

    private static void ReconcileFinalizedRecordingUsage(
        ITvAirPluginRuntimeContext context, IEnumerable<TvAirRecordingHistoryDto> history, string trigger)
    {
        EnsureUsageTotalsInitialized(context);
        var newCount = 0;
        AIrhythmUsageTotals totals;
        lock (Gate)
        {
            if (!_usageTotalsInitialized || !ReferenceEquals(_runtimeContext, context)) return;
            foreach (var item in history)
            {
                if (!item.ResultFinalized || !IsAdmittedRecording(item)
                    || (item.ActualEnd ?? item.End) < _usageRecordingAccountingStart)
                    continue;
                var recordingIdentity = UsageRecordingIdentity(item);
                if (string.IsNullOrWhiteSpace(recordingIdentity)) continue;
                var receipt = UsageRecordingLedgerKey(recordingIdentity);
                if (UsageCountedRecordingKeys.Contains(receipt)) continue;
                // If the canonical fact store is temporarily unreadable, a historic v2 receipt
                // still proves this attempt was counted. Never increment while provenance is
                // unavailable: the verified recording-fact migration will attach its v3 alias.
                if (!_recordingFactsLoaded && UsageCountedRecordingKeys.Contains(
                        UsageRecordingLedgerKey(LegacyUsageRecordingIdentity(item))))
                    continue;
                UsageCountedRecordingKeys.Add(receipt);
                newCount++;
            }
            if (newCount == 0) return;
            totals = _usageTotals with { RecordingTotal = _usageTotals.RecordingTotal + newCount };
            _usageTotals = totals;
            _usageRecordingLedgerRevision++;
        }
        PersistUsageCounterState(context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"usage total increment kind=recording newCount={newCount} total={totals.RecordingTotal} trigger={trigger} provenance=confirmed_host_recording ledger=persisted");
#endif
    }

    private static void UpdateUsageTotalsFromRuntimeEvent(ITvAirPluginRuntimeContext context, string eventType, PluginEventEnvelope envelope)
    {
        EnsureUsageTotalsInitialized(context);
        bool counterReady;
        lock (Gate) counterReady = _usageTotalsInitialized;
        if (!string.Equals(eventType, "RecordingResultFinalized", StringComparison.OrdinalIgnoreCase))
            return;

        lock (Gate)
        {
            _verifiedReservationHistory = Array.Empty<TvAirReservationDto>();
            _verifiedReservationHistoryLoaded = false;
        }
        var recordingEntity = envelope.EntityId?.Trim() ?? string.Empty;
        var matched = envelope.Payload as TvAirRecordingHistoryDto;
        IReadOnlyList<TvAirRecordingHistoryDto> recent;
        try
        {
            recent = context.Recordings.ListHistory(new TvAirRecordingHistoryQueryDto
            {
                IncludeSystemEntries = false,
                Limit = 1000
            });
        }
        catch { recent = Array.Empty<TvAirRecordingHistoryDto>(); }
        if (matched is null || !matched.ResultFinalized)
            matched = FindFinalizedEventRecording(recent, recordingEntity, envelope.OccurredAt);

        // Hostのファイル識別子と録画履歴IDが一致しなくても、履歴内の確定録画を直接計上する。
        // 履歴投影が後着の場合は次の通常スナップショットで同一経路を再実行する。
        // Provenance may not have been saved when the Host publishes the finalization event.
        // First persist verified origin; never count a raw history row on its own.
        if (matched is null)
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog("recording finalization history projection pending action=retry_on_snapshot");
#endif
            return;
        }

        // Recording finalization persists recovery evidence independently of opening the UI or
        // preference-learning eligibility. A write failure retains the journal dirty month for retry.
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        if (AIrhythmRecoveryEvidencePolicy.IsDefective(matched))
            WriteDeveloperLog($"RECOVERY_FINALIZED_INTAKE station={matched.ServiceName} programme={matched.ProgramTitle} scheduled={matched.ScheduledStartTime:yyyy-MM-dd HH:mm} result=DEFECTIVE action=common_recovery_policy");
#endif
        if (matched.ResultFinalized)
        {
            TvAirReservationDto? origin = null;
            if (!string.IsNullOrWhiteSpace(matched.ReservationId))
            {
                try
                {
                    var candidate = context.Reservations.Get(matched.ReservationId);
                    if (candidate is not null && RecordingBelongsToReservationOccurrence(matched, candidate))
                        origin = candidate;
                }
                catch { /* The finalized recording is still saved, but its unverified origin grants no preference. */ }
            }
            var verifiedOrigin = origin is null ? Array.Empty<TvAirReservationDto>() : new[] { origin };
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var mergedFacts = MergeFinalizedRecordingFacts(context, new[] { matched }, verifiedOrigin);
            if (mergedFacts > 0)
                WriteDeveloperLog($"recording fact appended trigger=RecordingResultFinalized identity={UsageRecordingIdentity(matched)} totalFacts={GetRecordingFactCount()}");
#else
            _ = MergeFinalizedRecordingFacts(context, new[] { matched }, verifiedOrigin);
#endif
            ReconcileRecordingOrigins(context, verifiedOrigin);
            MergeRecoveryAttempts(context, new[] { matched });
            if (origin is not null && !AIrhythmPreferenceOriginPolicy.AllowsReservation(origin))
                return;
        }
        if (counterReady)
            ReconcileFinalizedRecordingUsage(context, new[] { matched }, "RecordingResultFinalized_payload");
    }

    public static AIrhythmSaveResult CancelReservation(IReadOnlyDictionary<string, string> payload)
    {
        if (!payload.TryGetValue("reservationId", out var reservationId) || string.IsNullOrWhiteSpace(reservationId))
            return new AIrhythmSaveResult(false, "予約を確認できませんでした");

        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new AIrhythmSaveResult(false, "予約を取り消せませんでした");

        try
        {
            var current = context.Reservations.Get(reservationId);
            if (current is null)
                return new AIrhythmSaveResult(true, "取消対象の予約はありません");
            if (ContainsAny(current.Status, "recording", "録画中"))
                return new AIrhythmSaveResult(false, "録画中の番組はここから取り消せません");

            var result = context.Reservations.Delete(new TvAirReservationDeleteDto
            {
                ReservationId = reservationId,
                Force = false
            });
            if (!result.Success)
                return new AIrhythmSaveResult(false, string.IsNullOrWhiteSpace(result.Message) ? "予約を取り消せませんでした" : result.Message);

            Invalidate("ReservationRemoved");
            return new AIrhythmSaveResult(true, "予約を取り消しました");
        }
        catch (Exception ex)
        {
            ReportFailure(context, "cancelReservation", ex);
            return new AIrhythmSaveResult(false, "予約を取り消せませんでした");
        }
    }

    public static AIrhythmSaveResult ReserveProgram(IReadOnlyDictionary<string, string> payload)
    {
        lock (ReservationCommandGate) return ReserveProgramCore(payload);
    }

    private static AIrhythmSaveResult ReserveProgramCore(IReadOnlyDictionary<string, string> payload)
    {
        if (!TryReadIdentity(payload, out var networkId, out var transportStreamId, out var serviceId, out var eventNumber)
            || !payload.TryGetValue("startTime", out var startText)
            || !DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var requestedStart))
            return new AIrhythmSaveResult(false, "番組を確認できませんでした");

        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new AIrhythmSaveResult(false, "予約できませんでした");

        try
        {
            payload.TryGetValue("safeEventInteractionId", out var interactionId);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var reserveRequestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            LogReserveRequest(interactionId, networkId, transportStreamId, serviceId, eventNumber);
#endif
            var recovery = payload.TryGetValue("recovery", out var recoveryText)
                && string.Equals(recoveryText, "true", StringComparison.OrdinalIgnoreCase);
            var identity = new AIrhythmEventIdentity(networkId, transportStreamId, serviceId, eventNumber, requestedStart);
            var program = context.ProgramGuide.GetEvent(new TvAirProgramEventKeyDto
            {
                NetworkId = networkId, TransportStreamId = transportStreamId,
                ServiceId = serviceId, EventNumber = eventNumber
            });
            // The ID lookup may select a different airing if the broadcaster reused the event number.
            // Fall back to a time- and service-scoped projection, never a complete learning capture.
            if (program is null || program.Start != requestedStart)
                program = context.ProgramGuide.ListEvents(new TvAirProgramGuideQueryDto
                {
                    NetworkId = networkId, TransportStreamId = transportStreamId, ServiceId = serviceId,
                    From = requestedStart, To = requestedStart.AddSeconds(1)
                }).FirstOrDefault(x => x.EventNumber == eventNumber && x.Start == requestedStart);
            if (program is null || program.NetworkId != networkId || program.TransportStreamId != transportStreamId
                || program.ServiceId != serviceId || program.EventNumber != eventNumber
                || program.Start != requestedStart || program.End <= DateTimeOffset.Now)
                return new AIrhythmSaveResult(false, "この番組は予約できません");

            // Check current Host reservations, including other owners and preference-excluded rows.
            if (context.Reservations.List(new TvAirReservationQueryDto { IncludeSystemEntries = true }).Any(x =>
                    x.NetworkId == networkId && x.TransportStreamId == transportStreamId
                    && x.ServiceId == serviceId && x.EventNumber == eventNumber
                    && (x.ScheduledStart ?? x.Start) == requestedStart
                    && !ContainsAny($"{x.Status} {x.Source} {x.Route}",
                        "cancel", "removed", "取消", "削除")))
                return new AIrhythmSaveResult(true, "予約済みです", Changed: false);

            // Do not overlap a new normal choice with an ambiguous recovery command for this occurrence.
            lock (Gate)
                if (PendingRecoveryOrigins.TryGetValue(identity, out var pending)
                    && pending.Any(x => DateTimeOffset.Now <= x.RequestedAt.AddMinutes(5)))
                    return new AIrhythmSaveResult(false, "直前の予約結果を確認できませんでした");

            var receiptKey = recovery ? Guid.NewGuid().ToString("N") : string.Empty;
            var origin = recovery ? new AIrhythmRecoveryReservationOrigin(identity, DateTimeOffset.Now) : null;
            if (origin is not null && !SaveRecoveryOrigin(context, receiptKey, origin))
                return new AIrhythmSaveResult(false, "取り直し予約の情報を保存できませんでした");
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var preChoiceCalibrationStaged = !recovery && AIrhythmRecommendationEngine.TryStagePreChoiceCalibrationCandidate(networkId, transportStreamId, serviceId, eventNumber, requestedStart);
            WriteDeveloperLog($"EVIDENCE_CALIBRATION_PRECHOICE result={(preChoiceCalibrationStaged ? "STAGED" : "SKIPPED")} event={networkId}:{transportStreamId}:{serviceId}:{eventNumber} recovery={recovery} targetLeakagePrevented=True scoreMutation=False");
            var reserveCommandStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var result = context.Reservations.Add(new TvAirReservationCreateDto
            {
                NetworkId = program.NetworkId,
                TransportStreamId = program.TransportStreamId,
                ServiceId = program.ServiceId,
                EventId = program.EventNumber,
                ProgramTitle = program.Title,
                ServiceName = program.ServiceName,
                Start = program.Start,
                End = program.End,
                PreMarginMinutes = 0,
                PostMarginMinutes = 0,
                Intent = TvAirReservationIntent.InteractiveProgramEvent,
                ChannelArgument = null,
                AllowChain = false,
                ChainPreviousReservationId = null
            });
            if (!result.Success)
            {
                if (origin is not null) RemoveRecoveryOrigin(context, receiptKey);
                var failureMessage = string.IsNullOrWhiteSpace(result.Message) ? "予約できませんでした" : result.Message;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                LogReserveResult(interactionId, networkId, transportStreamId, serviceId, eventNumber, false, failureMessage);
#endif
                return new AIrhythmSaveResult(false, failureMessage);
            }

            if (origin is not null && !string.IsNullOrWhiteSpace(result.ReservationId))
            {
                // Add has committed. A receipt update failure must not falsely report reservation failure.
                try
                {
                    ConfirmRecoveryOrigin(context, receiptKey, origin with { ReservationId = result.ReservationId });
                }
                catch (Exception ex) { ReportFailure(context, "recoveryOriginConfirmation", ex); }
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            LogReserveResult(interactionId, networkId, transportStreamId, serviceId, eventNumber, true, string.Empty);
            WriteDeveloperLog($"RESERVATION_COMMAND_TIMING recovery={recovery} hostAddAndReceiptMs={System.Diagnostics.Stopwatch.GetElapsedTime(reserveCommandStarted).TotalMilliseconds:F0} totalMs={System.Diagnostics.Stopwatch.GetElapsedTime(reserveRequestStarted).TotalMilliseconds:F0} fullCapture=False");
#endif
            Invalidate("ReservationAdded");
            return new AIrhythmSaveResult(true, "予約しました");
        }
        catch (Exception ex)
        {
            ReportFailure(context, "reserveProgram", ex);
            return new AIrhythmSaveResult(false, "予約できませんでした");
        }
    }



    private static bool TryReadIdentity(IReadOnlyDictionary<string, string> payload, out int networkId, out int transportStreamId, out int serviceId, out int eventNumber)
    {
        networkId = transportStreamId = serviceId = eventNumber = 0;
        return payload.TryGetValue("networkId", out var nid) && int.TryParse(nid, NumberStyles.Integer, CultureInfo.InvariantCulture, out networkId) &&
               payload.TryGetValue("transportStreamId", out var tsid) && int.TryParse(tsid, NumberStyles.Integer, CultureInfo.InvariantCulture, out transportStreamId) &&
               payload.TryGetValue("serviceId", out var sid) && int.TryParse(sid, NumberStyles.Integer, CultureInfo.InvariantCulture, out serviceId) &&
               payload.TryGetValue("eventId", out var eid) && int.TryParse(eid, NumberStyles.Integer, CultureInfo.InvariantCulture, out eventNumber);
    }

    private static int GetRecordingFactCount()
    {
        lock (Gate) return RecordingFacts.Count;
    }

    public static AIrhythmRuntimeSnapshot Capture()
    {
        // 保存・読込 — Web画面とプラグインイベントが同時に再描画を要求しても、 同一の複数Source Snapshotを一度だけ取得する。
        lock (CaptureGate)
        {
            ITvAirPluginRuntimeContext? context;
            long captureGeneration;
            lock (Gate)
            {
                context = _runtimeContext;
                if (_cachedSnapshot is not null)
                    return _cachedSnapshot;
                captureGeneration = _cacheGeneration;
            }
            if (context is null)
                return Empty("番組情報を読み込めませんでした");

            var now = DateTimeOffset.Now;
            var errors = new List<string>();
            IReadOnlyList<TvAirProgramEventDto> events = Array.Empty<TvAirProgramEventDto>();
            IReadOnlyList<TvAirReservationDto> reservations = Array.Empty<TvAirReservationDto>();
            IReadOnlyList<TvAirReservationDto> reservationRecords = Array.Empty<TvAirReservationDto>();
            IReadOnlyList<TvAirKeywordRuleDto> keywordRules = Array.Empty<TvAirKeywordRuleDto>();
            IReadOnlyList<TvAirRecordingHistoryDto> history = Array.Empty<TvAirRecordingHistoryDto>();
            IReadOnlyList<TvAirRecordingHistoryDto> recoveryHistory = Array.Empty<TvAirRecordingHistoryDto>();
            IReadOnlyList<TvAirRecordingHistoryDto> recoveryClean = Array.Empty<TvAirRecordingHistoryDto>();
            IReadOnlyList<TvAirRecordingSessionDto> active = Array.Empty<TvAirRecordingSessionDto>();
            IReadOnlyList<TvAirServiceDto> channels = Array.Empty<TvAirServiceDto>();
            IReadOnlyList<TvAirTunerStatusDto> tuners = Array.Empty<TvAirTunerStatusDto>();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var programRaw = 0;
            var reservationRaw = 0;
            var historyRaw = 0;
            var channelRaw = 0;
#endif
            var reservationEvidenceVerified = false;

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var hostCaptureStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var snapshotResult = ReadRuntimeSnapshot(context);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"HOST_SNAPSHOT_TIMING elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(hostCaptureStarted).TotalMilliseconds:0} success={snapshotResult.Success}");
#endif
            AIrhythmRuntimeSnapshot? lastSuccessfulSnapshot = null;
            if (!snapshotResult.Success)
            {
                ReportFailure(context, "dataSnapshot", snapshotResult.Error ?? new InvalidOperationException("Snapshot could not be read."));
                lock (Gate)
                {
                    if (ReferenceEquals(_runtimeContext, context))
                        lastSuccessfulSnapshot = _lastSuccessfulSnapshot;
                }

                if (lastSuccessfulSnapshot is null)
                {
                    errors.Add("番組情報");
                    errors.Add("予約");
                    errors.Add("録画実績");
                    errors.Add("チャンネル");
                    errors.Add("チューナー状態");
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                else
                {
                    WriteDeveloperLog($"snapshot fallback result=USED reason=runtime_capture_conflict previousProgram={lastSuccessfulSnapshot.Events.Count} previousReservations={lastSuccessfulSnapshot.Reservations.Count} previousHistory={lastSuccessfulSnapshot.History.Count} cachePolicy=return_only_no_generation_cache retryNextCapture=True");
                }
#endif
            }
            else
            {
                var data = snapshotResult.Data!;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                programRaw = data.ProgramEvents.Count;
                reservationRaw = data.Reservations.Count;
                channelRaw = data.Channels.Count;
#endif

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var historyPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var hostRecordingHistory = ReadCanonicalRecordingHistory(context, data.RecordingHistory, out var recordingHistorySource);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var originsPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var originRecords = ReadReservationOrigins(context, data.Reservations);
                // Current Host reservation projection; terminal origins are used only for recording provenance.
                reservationRecords = data.Reservations
                    .Where(x => x.NetworkId > 0 && x.TransportStreamId > 0 && x.ServiceId > 0 && x.EventNumber > 0)
                    .OrderBy(x => x.Start)
                    .ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var factsPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var recordingFactHistory = GetRecordingFactHistory(context, hostRecordingHistory, originRecords, out var seededRecordingFacts);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var admittedHostHistory = SelectAdmittedHostHistory(hostRecordingHistory, originRecords);
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                historyRaw = recordingFactHistory.Count;
#endif

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var projectionPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                events = data.ProgramEvents
                    .Where(x => !string.IsNullOrWhiteSpace(x.Title) && x.End > now && x.Start < now.AddDays(14))
                    .OrderBy(x => x.Start)
                    .ToArray();
                reservations = reservationRecords
                    .Where(IsUsefulReservation)
                    .ToArray();
                // 録画実績・復旧 — A completed recording and its quality observations must remain available after the Host
                // history window moves on. Failed Host rows participate in recovery facts, not positive preference
                // learning. This projection alone does not authorize episode-exact re-recording.
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var recoveryPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var allRecordingFacts = GetAllFactualRecordingHistory(context);
                var recoveryResetCutoff = GetDataResetCutoff(context);
                // Host history can survive a user-requested data reset; prevent resurrection
                // through both the persisted journal and the direct on-screen fallback.
                var eligibleHostRecovery = hostRecordingHistory
                    .Where(x => recoveryResetCutoff is null
                        || (x.ActualStart ?? x.Start) >= recoveryResetCutoff.Value).ToArray();
                recoveryClean = VerifiedRecoveryCleanHistory(allRecordingFacts, eligibleHostRecovery, recoveryResetCutoff);
                MergeRecoveryAttempts(context, eligibleHostRecovery, allRecordingFacts);
                // All three sources are factual; preference admission never filters recovery.
                // Persistent failed attempts survive expiry of the Host's history window.
                var factualRecoveryHistory = GetPersistedRecoveryHistory(context, events)
                    .Concat(allRecordingFacts.Where(AIrhythmRecoveryEvidencePolicy.IsDefective))
                    .Concat(eligibleHostRecovery.Where(AIrhythmRecoveryEvidencePolicy.IsDefective))
                    .Where(x => (x.ActualStart ?? x.Start) <= now)
                    .Where(x => !string.IsNullOrWhiteSpace(x.ProgramTitle))
                    .GroupBy(UsageRecordingIdentity, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(x => x.QualityDataAvailable)
                        .ThenByDescending(x => AIrhythmRecoveryEvidencePolicy.HasVerifiedCompleteQuality(x)).First())
                    .OrderByDescending(x => x.ActualStart ?? x.Start)
                    .ToArray();
                var recoveryResolution = new AIrhythmRecommendationEngine.RecoveryResolutionIndex(recoveryClean);
                recoveryHistory = factualRecoveryHistory.Where(recoveryResolution.NeedsRecovery).ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var auditPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
                AuditRecoveryEpgCandidates(context, events,
                    recoveryHistory.Select(UsageRecordingIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase));
#endif
                history = recordingFactHistory;
                lock (Gate) reservationEvidenceVerified = _recordingFactsLoaded
                    && _verifiedReservationHistoryLoaded && RecordingFactsDirtyMonths.Count == 0
                    && recordingHistorySource == "Recordings.ListHistory"
                    && _cacheGeneration == captureGeneration;
                if (reservationEvidenceVerified)
                {
                    ReconcileAdmittedReservationUsage(context, data.Reservations, recordingFactHistory);
                    PruneUnbackedRecoveryOrigins(context, data.Reservations, allRecordingFacts.Concat(eligibleHostRecovery).Concat(factualRecoveryHistory), now);
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                ReportRecordingQualityPersistence(recordingFactHistory, admittedHostHistory, recoveryHistory);
#endif
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"canonical recording facts source=AIrhythm.PersistentRecordingFacts facts={history.Count} seeded={seededRecordingFacts} hostRaw={hostRecordingHistory.Count} hostSource={recordingHistorySource} snapshotRaw={data.RecordingHistory.Count} retention=append_success_terminal_no_host_deletion consumers=score,localEvidence,dashboard,selection,discovery,search,interest");
                #endif
                var eligibleReservationIds = data.Reservations
                    .Where(AIrhythmPreferenceOriginPolicy.AllowsReservation)
                    .Select(x => x.ReservationId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                active = data.ActiveRecordings
                    .Where(x => eligibleReservationIds.Contains(x.ReservationId))
                    .ToArray();
                channels = data.Channels
                    .Where(x => x.IsEnabled)
                    .OrderBy(x => x.DisplayOrder)
                    .ThenBy(x => x.ServiceName, StringComparer.Ordinal)
                    .ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var endPhaseTick = System.Diagnostics.Stopwatch.GetTimestamp();
                WriteDeveloperLog($"SNAPSHOT_POST_OPEN_TIMING historyMs={System.Diagnostics.Stopwatch.GetElapsedTime(historyPhaseTick, originsPhaseTick).TotalMilliseconds:0} originsMs={System.Diagnostics.Stopwatch.GetElapsedTime(originsPhaseTick, factsPhaseTick).TotalMilliseconds:0} factsMs={System.Diagnostics.Stopwatch.GetElapsedTime(factsPhaseTick, projectionPhaseTick).TotalMilliseconds:0} projectionMs={System.Diagnostics.Stopwatch.GetElapsedTime(projectionPhaseTick, recoveryPhaseTick).TotalMilliseconds:0} recoveryMs={System.Diagnostics.Stopwatch.GetElapsedTime(recoveryPhaseTick, auditPhaseTick).TotalMilliseconds:0} auditMs={System.Diagnostics.Stopwatch.GetElapsedTime(auditPhaseTick, endPhaseTick).TotalMilliseconds:0}");
#endif
                tuners = data.Tuners;
            }

            try
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var ruleReadTick = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                keywordRules = context.Rules.ListKeywordRules(new TvAirRuleQueryDto { Enabled = true, Limit = 10000 })
                    .Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.Pattern))
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.RuleId)
                    .ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"SNAPSHOT_RULE_TIMING elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(ruleReadTick).TotalMilliseconds:0}");
#endif
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                // 録画実績・復旧 — Discovery can operate without rule metadata. Treat this as a degraded knownness signal
                // instead of a core snapshot failure; reservations/history remain authoritative.
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"DISCOVERY_KEYWORD_RULE_READ result=FAILED type={ex.GetType().Name} fallback=reservation_and_history_only");
                #endif
            }

            var advanced = new AIrhythmAdvancedSnapshot(active);

            var settings = ReadSettings(context, out var revision);
            if (!snapshotResult.Success && lastSuccessfulSnapshot is not null)
            {
                // 保存・読込 — Never cache the fallback as the current generation: the very next capture must attempt a fresh
                // Host snapshot again. Settings are refreshed independently so a transient data race cannot roll back a
                // user setting change in the rendered page.
                var fallback = lastSuccessfulSnapshot with
                {
                    Settings = settings,
                    SettingsRevision = revision,
                    ReservationEvidenceGeneration = -1
                };
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                ReportDeveloperSnapshot(context, fallback);
#endif
                return fallback;
            }

            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var diagnostics = new AIrhythmRuntimeDiagnostics(
                programRaw, events.Count, reservationRaw, reservations.Count, historyRaw, history.Count, channelRaw, channels.Count, errors.ToArray());
            #endif

            var coreFailureCount = errors.Count(x => x is "番組情報" or "予約" or "録画実績");
            var snapshot = coreFailureCount == 3
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                ? Empty("番組情報を読み込めませんでした", settings, revision, diagnostics)
#else
                ? Empty("番組情報を読み込めませんでした", settings, revision)
#endif
                : new AIrhythmRuntimeSnapshot(
                    true,
                    errors.Count == 0 ? string.Empty : $"{string.Join("・", errors.Distinct())}を読み込めませんでした",
                    events, reservations, reservationRecords, keywordRules, history, recoveryHistory, channels, tuners, advanced, settings
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    , revision, diagnostics);
#else
                    , revision);
#endif
            snapshot = snapshot with { RecoveryCleanHistory = recoveryClean,
                ReservationEvidenceGeneration = reservationEvidenceVerified ? captureGeneration : -1 };

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            ReportDeveloperSnapshot(context, snapshot);
#endif
            lock (Gate)
            {
                if (ReferenceEquals(_runtimeContext, context) && snapshotResult.Success)
                    _lastSuccessfulSnapshot = snapshot;
                if (ReferenceEquals(_runtimeContext, context) && snapshotResult.Success && _cacheGeneration == captureGeneration)
                    _cachedSnapshot = snapshot;
            }
            return snapshot;
        }
    }

    private static IReadOnlyList<TvAirRecordingHistoryDto> ReadCanonicalRecordingHistory(
        ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirRecordingHistoryDto> snapshotFallback,
        out string source)
    {
        try
        {
            var fullHistory = context.Recordings.ListHistory(new TvAirRecordingHistoryQueryDto
            {
                IncludeSystemEntries = false,
                Limit = 10000
            });

            if (fullHistory.Count > 0 || snapshotFallback.Count == 0)
            {
                source = "Recordings.ListHistory";
                return fullHistory;
            }
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"canonical recording history primary read failed type={ex.GetType().Name} fallback=snapshot");
            #endif
        }

        source = "DataSnapshot.recording-history(fallback)";
        return snapshotFallback;
    }

    private static SnapshotReadResult ReadRuntimeSnapshot(ITvAirPluginRuntimeContext context)
    {
        const int maxAttempts = 3;
        SnapshotReadResult? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            last = ReadRuntimeSnapshotOnce(context);
            if (last.Success)
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (attempt > 1)
                    WriteDeveloperLog($"snapshot retry result=RECOVERED attempts={attempt} policy=full_snapshot_retry_on_transient_conflict");
#endif
                return last;
            }

            if (!IsTransientSnapshotConflict(last.Error) || attempt == maxAttempts)
                break;

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"snapshot retry result=RETRY attempt={attempt}/{maxAttempts} reason=transient_host_revision_change policy=full_snapshot_reopen");
#endif
            Thread.Sleep(attempt * 20);
        }

        return last ?? SnapshotReadResult.Fail(new InvalidOperationException("Snapshot could not be read."));
    }

    private static bool IsTransientSnapshotConflict(Exception? error)
    {
        if (error is null) return false;
        if (error is InvalidOperationException &&
            error.Message.Contains("Data changed while the snapshot was being captured", StringComparison.OrdinalIgnoreCase))
            return true;
        return error.Message.Contains("revision", StringComparison.OrdinalIgnoreCase) ||
               error.Message.Contains("changed while", StringComparison.OrdinalIgnoreCase);
    }

    private static SnapshotReadResult ReadRuntimeSnapshotOnce(ITvAirPluginRuntimeContext context)
    {
        VerifiedHostSnapshot? previous;
        lock (Gate)
            previous = ReferenceEquals(_runtimeContext, context) ? _verifiedHostSnapshot : null;
        var request = new TvAirSnapshotOpenRequest("multi", previous?.Revision)
        {
            SourceIds = RuntimeSnapshotSources
        };

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var snapshotOpenStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        TvAirOperationResult<TvAirSnapshotDescriptor> OpenMeasured(TvAirSnapshotOpenRequest capture)
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var result = context.Data.OpenSnapshot(capture);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"HOST_SNAPSHOT_CALL conditional={capture.KnownRevision is not null} elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} success={result.Succeeded} error={result.Error?.Code}");
#endif
            return result;
        }

        // ReadRuntimeSnapshot owns the bounded retry budget, including conflicts during paging.
        var opened = OpenMeasured(request);
        // A Host that does not accept the conditional request still supports the ordinary capture path.
        if (previous is not null && opened is { Succeeded: false }
            && opened.Error?.Code != TvAirErrorCode.RevisionConflict)
            opened = OpenMeasured(request with { KnownRevision = null });

        if (opened is { Succeeded: true, Value: { NotModified: true } unchanged })
        {
            if (!string.IsNullOrWhiteSpace(unchanged.SnapshotId))
                try { context.Data.CloseSnapshot(unchanged.SnapshotId); } catch { }
            if (previous is not null && previous.Matches(unchanged))
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"HOST_SNAPSHOT_PHASE_TIMING openMs={System.Diagnostics.Stopwatch.GetElapsedTime(snapshotOpenStarted).TotalMilliseconds:0} pagingMs=0 projectionMs=0");
                WriteDeveloperLog("HOST_SNAPSHOT_REUSE result=HIT scope=all_sources revision=exact current_policy_recomputed=True");
#endif
                return SnapshotReadResult.Ok(previous.Data);
            }
            // No verified matching metadata: request an unconditional snapshot instead of guessing.
            opened = OpenMeasured(request with { KnownRevision = null });
        }
        if (opened is { Succeeded: false } && opened.Error?.Code == TvAirErrorCode.RevisionConflict)
            return SnapshotReadResult.Fail(new InvalidOperationException("Snapshot revision conflict: " + opened.Error?.Message));
        if (opened is null || !opened.Succeeded || opened.Value is not { NotModified: false } descriptor
            || string.IsNullOrWhiteSpace(descriptor.SnapshotId))
            return SnapshotReadResult.Fail(new InvalidOperationException(opened?.Error?.Message ?? "Snapshot could not be opened."));

        var snapshotId = descriptor.SnapshotId!;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var snapshotOpenedAt = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            // A normal descriptor can also prove that the exact published rows are unchanged.
            if (previous is not null && previous.Matches(descriptor))
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"HOST_SNAPSHOT_PHASE_TIMING openMs={System.Diagnostics.Stopwatch.GetElapsedTime(snapshotOpenStarted, snapshotOpenedAt).TotalMilliseconds:0} pagingMs=0 projectionMs=0");
                WriteDeveloperLog("HOST_SNAPSHOT_REUSE result=HIT scope=all_sources revision=exact paging=skipped current_policy_recomputed=True");
#endif
                return SnapshotReadResult.Ok(previous.Data);
            }
            var grouped = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            string? cursor = null;
            do
            {
                var pageResult = context.Data.ReadSnapshot(new TvAirSnapshotReadRequest(snapshotId, 1000, cursor));
                if (!pageResult.Succeeded || pageResult.Value is null)
                    return SnapshotReadResult.Fail(new InvalidOperationException(pageResult.Error?.Message ?? "Snapshot could not be read."));

                if (!string.Equals(pageResult.Value.Revision, descriptor.Revision, StringComparison.Ordinal))
                    return SnapshotReadResult.Fail(new InvalidOperationException("Snapshot revision changed during paging."));
                foreach (var raw in pageResult.Value.Items)
                {
                    if (!TryReadSnapshotItem(raw, out var sourceId, out var value))
                        continue;
                    if (!grouped.TryGetValue(sourceId, out var list))
                    {
                        list = new List<object>();
                        grouped[sourceId] = list;
                    }
                    list.Add(value);
                }
                cursor = pageResult.Value.NextCursor;
            }
            while (!string.IsNullOrWhiteSpace(cursor));

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var snapshotPagedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var reusedSources = 0;
#endif
            IReadOnlyList<T> Project<T>(string sourceId, IReadOnlyList<T>? prior)
            {
                if (prior is not null && previous is not null && previous.MatchesSource(descriptor, sourceId)
                    && descriptor.SourceItemCounts.TryGetValue(sourceId, out var count)
                    && prior.Count == count && (grouped.TryGetValue(sourceId, out var items) ? items.Count : 0) == count)
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    reusedSources++;
#endif
                    return prior;
                }
                return ConvertItems<T>(grouped, sourceId);
            }
            var data = new RuntimeSnapshotData(
                Project("program-guide", previous?.Data.ProgramEvents),
                Project("reservations", previous?.Data.Reservations),
                Project("recording-history", previous?.Data.RecordingHistory),
                Project("recording-active", previous?.Data.ActiveRecordings),
                Project("channels", previous?.Data.Channels),
                Project("tuners", previous?.Data.Tuners));
            // A partially converted or unverifiable snapshot is never used as a revision cache.
            var verified = VerifiedHostSnapshot.Create(descriptor, data);
            lock (Gate)
                if (ReferenceEquals(_runtimeContext, context)) _verifiedHostSnapshot = verified;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"HOST_SNAPSHOT_PHASE_TIMING openMs={System.Diagnostics.Stopwatch.GetElapsedTime(snapshotOpenStarted, snapshotOpenedAt).TotalMilliseconds:0} pagingMs={System.Diagnostics.Stopwatch.GetElapsedTime(snapshotOpenedAt, snapshotPagedAt).TotalMilliseconds:0} projectionMs={System.Diagnostics.Stopwatch.GetElapsedTime(snapshotPagedAt).TotalMilliseconds:0}");
            WriteDeveloperLog($"HOST_SNAPSHOT_REUSE result=READ reusedSources={reusedSources}/{RuntimeSnapshotSources.Length} verified={verified is not null} current_policy_recomputed=True");
#endif
            return SnapshotReadResult.Ok(data);
        }
        catch (Exception ex)
        {
            return SnapshotReadResult.Fail(ex);
        }
        finally
        {
            try { context.Data.CloseSnapshot(snapshotId); } catch { }
        }
    }

    private static bool TryReadSnapshotItem(object raw, out string sourceId, out object value)
    {
        if (raw is TvAirSnapshotItem item)
        {
            sourceId = item.SourceId;
            value = item.Value;
            return true;
        }

        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("sourceId", out var sourceProperty) &&
                element.TryGetProperty("value", out var valueProperty))
            {
                sourceId = sourceProperty.GetString() ?? string.Empty;
                value = valueProperty.Clone();
                return !string.IsNullOrWhiteSpace(sourceId);
            }
        }

        sourceId = string.Empty;
        value = raw;
        return false;
    }

    private static IReadOnlyList<T> ConvertItems<T>(IReadOnlyDictionary<string, List<object>> grouped, string sourceId)
    {
        if (!grouped.TryGetValue(sourceId, out var source))
            return Array.Empty<T>();
        var result = new List<T>(source.Count);
        foreach (var item in source)
        {
            if (item is T typed)
            {
                result.Add(typed);
                continue;
            }
            try
            {
                if (item is JsonElement element)
                {
                    var value = element.Deserialize<T>(JsonOptions);
                    if (value is not null) result.Add(value);
                }
                else
                {
                    var value = JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(item, JsonOptions), JsonOptions);
                    if (value is not null) result.Add(value);
                }
            }
            catch
            {
                // 保存・読込 — 不正な1件だけを除外し、同じSnapshot内の残りを利用する。
            }
        }
        return result;
    }

    private static readonly string[] RuntimeSnapshotSources =
        { "program-guide", "reservations", "recording-history", "recording-active", "channels", "tuners" };

    private sealed record VerifiedHostSnapshot(string Revision, string SchemaVersion,
        IReadOnlyDictionary<string, string> SourceRevisions, IReadOnlyDictionary<string, int> SourceCounts,
        RuntimeSnapshotData Data)
    {
        internal bool MatchesSource(TvAirSnapshotDescriptor descriptor, string sourceId)
            => string.Equals(SchemaVersion, descriptor.SchemaVersion, StringComparison.Ordinal)
                && SourceRevisions.TryGetValue(sourceId, out var revision)
                && descriptor.SourceRevisions.TryGetValue(sourceId, out var nextRevision)
                && string.Equals(revision, nextRevision, StringComparison.Ordinal)
                && SourceCounts.TryGetValue(sourceId, out var count)
                && descriptor.SourceItemCounts.TryGetValue(sourceId, out var nextCount) && count == nextCount;

        internal bool Matches(TvAirSnapshotDescriptor descriptor)
            => string.Equals(Revision, descriptor.Revision, StringComparison.Ordinal)
                && descriptor.ItemCount == SourceCounts.Values.Sum()
                && RuntimeSnapshotSources.All(source => MatchesSource(descriptor, source));

        internal static VerifiedHostSnapshot? Create(TvAirSnapshotDescriptor descriptor, RuntimeSnapshotData data)
        {
            var counts = new[] { data.ProgramEvents.Count, data.Reservations.Count, data.RecordingHistory.Count,
                data.ActiveRecordings.Count, data.Channels.Count, data.Tuners.Count };
            if (string.IsNullOrWhiteSpace(descriptor.Revision) || string.IsNullOrWhiteSpace(descriptor.SchemaVersion)
                || descriptor.ItemCount != counts.Sum()) return null;
            var revisions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sourceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < RuntimeSnapshotSources.Length; i++)
            {
                var source = RuntimeSnapshotSources[i];
                if (!descriptor.SourceRevisions.TryGetValue(source, out var revision) || string.IsNullOrWhiteSpace(revision)
                    || !descriptor.SourceItemCounts.TryGetValue(source, out var count) || count != counts[i]) return null;
                revisions.Add(source, revision);
                sourceCounts.Add(source, count);
            }
            return new(descriptor.Revision, descriptor.SchemaVersion, revisions, sourceCounts, data);
        }
    }

    private sealed record RuntimeSnapshotData(
        IReadOnlyList<TvAirProgramEventDto> ProgramEvents,
        IReadOnlyList<TvAirReservationDto> Reservations,
        IReadOnlyList<TvAirRecordingHistoryDto> RecordingHistory,
        IReadOnlyList<TvAirRecordingSessionDto> ActiveRecordings,
        IReadOnlyList<TvAirServiceDto> Channels,
        IReadOnlyList<TvAirTunerStatusDto> Tuners);

    private sealed record SnapshotReadResult(bool Success, RuntimeSnapshotData? Data, Exception? Error)
    {
        public static SnapshotReadResult Ok(RuntimeSnapshotData data) => new(true, data, null);
        public static SnapshotReadResult Fail(Exception error) => new(false, null, error);
    }

    public static IReadOnlyList<string> GetRecentRhythmSearches()
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return Array.Empty<string>();
        try
        {
            var result = context.Storage.Get("rhythmSearch", "recent");
            if (!result.Succeeded || result.Value is null)
                return Array.Empty<string>();
            var json = result.Value.Value?.ToString();
            if (string.IsNullOrWhiteSpace(json))
                return Array.Empty<string>();
            var values = JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? Array.Empty<string>();
            return values
                .Select(x => NormalizeStoredRhythmSearch(x))
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static void RememberRhythmSearch(string query)
    {
        var normalized = NormalizeStoredRhythmSearch(query);
        if (normalized.Length == 0)
            return;
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return;
        try
        {
            var current = GetRecentRhythmSearches();
            var next = new[] { normalized }
                .Concat(current.Where(x => !string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)))
                .Take(8)
                .ToArray();
            if (current.SequenceEqual(next, StringComparer.Ordinal))
                return;
            var json = JsonSerializer.Serialize(next, JsonOptions);
            context.Storage.Set("rhythmSearch", "recent", json, expectedRevision: null);
        }
        catch
        {
            // 保存・読込 — 検索履歴の保存失敗は検索結果の表示を妨げない。
        }
    }

    private static AIrhythmServiceIdentity ServiceIdentityOf(AIrhythmInterestSignal value)
        => new(value.NetworkId, value.TransportStreamId, value.ServiceId);

    private static AIrhythmServiceIdentity ServiceIdentityOf(TvAirProgramEventDto value)
        => new(value.NetworkId, value.TransportStreamId, value.ServiceId);

    private static AIrhythmInterestSignal UpgradeLegacyInterestSignal(ITvAirPluginRuntimeContext context, AIrhythmInterestSignal value)
    {
        if (ServiceIdentityOf(value).IsValid)
        {
            try
            {
                var current = context.Channels.ListServices(new TvAirServiceQueryDto { Enabled = true })
                    .FirstOrDefault(x => x.NetworkId == value.NetworkId
                        && x.TransportStreamId == value.TransportStreamId
                        && x.ServiceId == value.ServiceId)?.ServiceName;
                return string.IsNullOrWhiteSpace(current) || string.Equals(current, value.ServiceName, StringComparison.Ordinal)
                    ? value
                    : value with { ServiceName = current };
            }
            catch
            {
                return value;
            }
        }

        if (string.IsNullOrWhiteSpace(value.ServiceName)) return value;
        try
        {
            var matches = context.Channels.ListServices(new TvAirServiceQueryDto { Enabled = true })
                .Where(x => string.Equals(x.ServiceName, value.ServiceName, StringComparison.OrdinalIgnoreCase))
                .Select(x => new AIrhythmServiceIdentity(x.NetworkId, x.TransportStreamId, x.ServiceId))
                .Where(x => x.IsValid)
                .Distinct()
                .Take(2)
                .ToArray();
            if (matches.Length != 1) return value;
            var match = matches[0];
            return value with
            {
                NetworkId = match.NetworkId,
                TransportStreamId = match.TransportStreamId,
                ServiceId = match.ServiceId
            };
        }
        catch
        {
            return value;
        }
    }

    private static IReadOnlyList<AIrhythmInterestSignal> LoadInterestSignals(bool requireResolvedIdentity)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null) return Array.Empty<AIrhythmInterestSignal>();
        try
        {
            var result = context.Storage.Get("rhythmSearch", "interestSignals");
            if (!result.Succeeded || result.Value is null) return Array.Empty<AIrhythmInterestSignal>();
            var json = result.Value.Value?.ToString();
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<AIrhythmInterestSignal>();
            var values = JsonSerializer.Deserialize<AIrhythmInterestSignal[]>(json, JsonOptions) ?? Array.Empty<AIrhythmInterestSignal>();
            var cutoff = DateTimeOffset.Now.AddYears(-2);
            var normalized = values
                .Where(x => x is not null)
                .Where(x => !string.IsNullOrWhiteSpace(x.EventId) && x.EventId.Length <= 512)
                .Where(x => !string.IsNullOrWhiteSpace(x.SeriesKey) && x.SeriesKey.Length <= 160)
                .Where(x => (x.Genre?.Length ?? 0) <= 80)
                .Where(x => (x.ServiceName?.Length ?? 0) <= 120)
                .Where(x => x.SelectedAt >= cutoff && x.SelectedAt <= DateTimeOffset.Now.AddMinutes(5))
                .Select(x => UpgradeLegacyInterestSignal(context, x))
                .ToArray();

            if (requireResolvedIdentity)
            {
                return normalized
                    .Where(x => ServiceIdentityOf(x).IsValid)
                    .GroupBy(x => $"{x.SeriesKey}|{ServiceIdentityOf(x)}", StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.OrderByDescending(y => y.SelectedAt).First())
                    .OrderByDescending(x => x.SelectedAt)
                    .Take(24)
                    .ToArray();
            }

            // 保存・読込 — 旧形式でidentityを一意に解決できない項目は、推測せず保存上だけ保持する。 推薦・集計・表示の正本には使わない。
            return normalized
                .GroupBy(x => ServiceIdentityOf(x).IsValid
                    ? $"resolved:{x.SeriesKey}|{ServiceIdentityOf(x)}"
                    : $"legacy:{x.EventId}", StringComparer.OrdinalIgnoreCase)
                .Select(x => x.OrderByDescending(y => y.SelectedAt).First())
                .OrderByDescending(x => x.SelectedAt)
                .Take(24)
                .ToArray();
        }
        catch
        {
            return Array.Empty<AIrhythmInterestSignal>();
        }
    }

    // 保存・読込 — Contributor fact IDs are `observation:<opaque ID>|<role>|<entity>`; the opaque observation
    // portion may itself contain '|'. Never split on the first separator. Group candidate suffixes by their
    // LAST segment to avoid repeatedly scanning all contributors for every persisted observation. Retain
    // dictionary insertion order, and verify the FULL key boundary just as the original EndsWith check did.
    private sealed record ContributorFactSuffixCandidate(string Key, string FullSuffix);

    private static Dictionary<string, List<ContributorFactSuffixCandidate>> BuildContributorFactSuffixIndex(
        IEnumerable<string> contributorKeys)
    {
        var index = new Dictionary<string, List<ContributorFactSuffixCandidate>>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in contributorKeys)
        {
            var separator = key.LastIndexOf('|');
            var finalSegment = key[(separator + 1)..];
            if (!index.TryGetValue(finalSegment, out var candidates))
                index[finalSegment] = candidates = new List<ContributorFactSuffixCandidate>(1);
            candidates.Add(new ContributorFactSuffixCandidate(key, "|" + key));
        }
        return index;
    }

    private static string? FindContributorFactSuffix(
        string factId,
        IReadOnlyDictionary<string, List<ContributorFactSuffixCandidate>> index)
    {
        var separator = factId.LastIndexOf('|');
        if (separator < 0 || !index.TryGetValue(factId[(separator + 1)..], out var candidates))
            return null;
        foreach (var candidate in candidates)
        {
            if (factId.EndsWith(candidate.FullSuffix, StringComparison.OrdinalIgnoreCase))
                return candidate.Key;
        }
        return null;
    }

    public static AIrhythmLearnedUserModelState ObserveLearnedUserModel(
        IEnumerable<AIrhythmUserModelObservation> source,
        IReadOnlyDictionary<string, string>? verifiedWorkAliases = null,
        AIrhythmRuntimeSnapshot? authority = null)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAllocStart = GC.GetAllocatedBytesForCurrentThread();
#endif

        static Dictionary<string, double> CopyMap(Dictionary<string, double>? sourceMap)
            => sourceMap is null
                ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(sourceMap, StringComparer.OrdinalIgnoreCase);

        var state = new AIrhythmLearnedUserModelState(
            LearnedUserModelSchemaVersion,
            0,
            DateTimeOffset.MinValue,
            Array.Empty<string>(),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loadedObservations = 0L;
#endif
        // 保存・読込 — Fail closed: unreadable existing learning data must never be overwritten by an apparently
        // fresh in-memory model. The storage revision is the write CAS.
        var mayPersistUserModel = context is not null;
        long? observedUserModelRevision = null;
        Dictionary<string, string>? retiredBindings = null;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loadedContributorMappings = 0;
        var loadedContributorFactIds = 0;
        var storedContributorSaveStatus = "not_required";
#endif

        if (context is not null)
        {
            try
            {
                var stored = context.Storage.Get(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey);
                // 処理条件 — EntityNotFound is a genuine empty installation. Every other read failure (including permission,
                // disconnect, malformed data and a newer schema) must preserve the stored original without a write.
                if (!stored.Succeeded)
                    mayPersistUserModel = stored.Error?.Code == TvAirErrorCode.EntityNotFound;
                else if (stored.Value is null)
                    mayPersistUserModel = false;
                else
                {
                    observedUserModelRevision = stored.Value.Revision;
                    var json = stored.Value.Value?.ToString();
                    if (string.IsNullOrWhiteSpace(json))
                        mayPersistUserModel = false;
                    else
                    {
                        var loaded = DeserializeLearnedUserModel(json, stored.Value.Revision);
                        retiredBindings = ReadRetiredAiringBindings(json);
                        if (loaded is not null && loaded.SchemaVersion == LearnedUserModelSchemaVersion)
                        {
                        var basePreferenceCompatible = loaded.BasePreferenceLogicVersion == BasePreferenceLogicVersion;
                        state = loaded with
                        {
                            ObservationCount = basePreferenceCompatible ? loaded.ObservationCount : 0,
                            SeenObservationIds = basePreferenceCompatible
                                ? loaded.SeenObservationIds ?? Array.Empty<string>()
                                : Array.Empty<string>(),
                            WorkWeights = basePreferenceCompatible
                                ? CopyMap(loaded.WorkWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            GenreWeights = basePreferenceCompatible
                                ? CopyMap(loaded.GenreWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            TermWeights = basePreferenceCompatible
                                ? CopyMap(loaded.TermWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            ServiceWeights = basePreferenceCompatible
                                ? CopyMap(loaded.ServiceWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            HourWeights = basePreferenceCompatible
                                ? CopyMap(loaded.HourWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            // 推薦・学習 — Contributor extraction is independently versioned so parser corrections can rebuild only this
                            // axis without discarding established contributor evidence.
                            ContributorWeights = loaded.ContributorLogicVersion == ContributorLogicVersion
                                ? CopyMap(loaded.ContributorWeights)
                                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                            SeenContributorObservationIds = loaded.ContributorLogicVersion == ContributorLogicVersion
                                ? loaded.SeenContributorObservationIds ?? Array.Empty<string>()
                                : Array.Empty<string>(),
                            ContributorLogicVersion = ContributorLogicVersion,
                            ContributorFactWorkKeys = loaded.ContributorLogicVersion == ContributorLogicVersion
                                ? new Dictionary<string, string>(loaded.ContributorFactWorkKeys ?? new Dictionary<string, string>(), StringComparer.Ordinal)
                                : new Dictionary<string, string>(StringComparer.Ordinal),
                            BasePreferenceLogicVersion = BasePreferenceLogicVersion,
                            // 処理条件 — Retain only recorded per-observation weights; never reconstruct historical intent from current
                            // keyword rule definitions.
                            BaseEvidenceLedger = basePreferenceCompatible
                                ? new Dictionary<string, AIrhythmBaseEvidenceLedgerEntry>(
                                    loaded.BaseEvidenceLedger ?? new Dictionary<string, AIrhythmBaseEvidenceLedgerEntry>(),
                                    StringComparer.Ordinal)
                                : new Dictionary<string, AIrhythmBaseEvidenceLedgerEntry>(StringComparer.Ordinal),
                            ContributorEvidenceLedger = loaded.ContributorLogicVersion == ContributorLogicVersion
                                ? new Dictionary<string, AIrhythmContributorEvidenceReceipt>(
                                    loaded.ContributorEvidenceLedger ?? new Dictionary<string, AIrhythmContributorEvidenceReceipt>(),
                                    StringComparer.Ordinal)
                                : new Dictionary<string, AIrhythmContributorEvidenceReceipt>(StringComparer.Ordinal)
                        };
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        loadedObservations = state.ObservationCount;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        loadedContributorMappings = state.ContributorFactWorkKeys?.Count ?? 0;
                        loadedContributorFactIds = state.SeenContributorObservationIds?.Length ?? 0;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        if (!basePreferenceCompatible)
                            WriteDeveloperLog($"USER_MODEL_BASE_MIGRATION result=REBUILD previousLogic={loaded.BasePreferenceLogicVersion} nextLogic={BasePreferenceLogicVersion} previousObservations={loaded.ObservationCount} rebuildContributorLogic={loaded.ContributorLogicVersion != ContributorLogicVersion} reason=program_origin_absence_from_all_learning_axes");
#endif
                        }
                        else
                            mayPersistUserModel = false;
                    }
                }
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
#else
            catch (Exception)
#endif
            {
                mayPersistUserModel = false;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"USER_MODEL_MEMORY result=LOAD_ERROR type={ex.GetType().Name} action=preserve_existing_storage");
#endif
            }
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAfterLoad = GC.GetAllocatedBytesForCurrentThread();
#endif
        var seen = new HashSet<string>(state.SeenObservationIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        var contributorSeen = new HashSet<string>(state.SeenContributorObservationIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        // 作品識別 — New provenance is attached only to observed identity pairs. Existing historical facts with no
        // accessible WorkKey stay unknown, never inferred from a current title.
        var contributorFactWorkKeys = state.ContributorFactWorkKeys ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var contributorProvenanceAdded = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var contributorProvenanceReused = 0;
#endif
        // 保存・読込 — The load path already creates local working maps and ledgers with their respective
        // comparers. Mutate that one working set, never the cached deserialized original.
        var baseEvidenceLedger = state.BaseEvidenceLedger ?? new Dictionary<string, AIrhythmBaseEvidenceLedgerEntry>(StringComparer.Ordinal);
        var contributorEvidenceLedger = state.ContributorEvidenceLedger ?? new Dictionary<string, AIrhythmContributorEvidenceReceipt>(StringComparer.Ordinal);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var ledgerNewEntries = 0;
#endif
        var cohortProvenanceBackfills = 0;
        var work = state.WorkWeights;
        var genre = state.GenreWeights;
        var terms = state.TermWeights;
        var service = state.ServiceWeights;
        var hour = state.HourWeights;
        var contributors = state.ContributorWeights
            ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var observationRows = source as IReadOnlyList<AIrhythmUserModelObservation> ?? source.ToArray();

        var observationCount = Math.Max(0, state.ObservationCount);
        var bookingEvidenceChanged = false;
        // Never infer absence from an incomplete or superseded snapshot. Reconcile against current reservations
        // and admitted recording facts together, including the old receipt format, in the same CAS as new observations.
        if (authority is not null && IsCurrentReservationEvidence(authority) && mayPersistUserModel)
        {
            var evidence = CurrentBookingEvidence(authority.ReservationRecords, authority.History);
            if (!ReconcileCurrentBookingEvidence(evidence, retiredBindings, seen, contributorSeen, baseEvidenceLedger,
                    contributorFactWorkKeys, contributorEvidenceLedger, work, genre, terms, service, hour, contributors,
                    ref observationCount, out bookingEvidenceChanged))
            {
                // Preserve the unreadable/incomplete legacy model on disk. Do not apply new votes to it.
                mayPersistUserModel = false;
                observationRows = Array.Empty<AIrhythmUserModelObservation>();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog("USER_MODEL_BOOKING_RECONCILE result=BLOCKED reason=unverifiable_legacy_credit original_preserved=True");
#endif
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            else WriteDeveloperLog($"USER_MODEL_BOOKING_RECONCILE result=OK changed={bookingEvidenceChanged} observations={observationCount} supportedBookings={evidence.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count()}");
#endif
        }
        else
        {
            mayPersistUserModel = false;
            observationRows = Array.Empty<AIrhythmUserModelObservation>();
        }

        // 作品識別 — Contributor facts are additive from the first occurrence. Metadata presence is one +1; a
        // matching positive SearchCast/keyword condition is a separate +1 under its tracked key. No minimum-work
        // gate is used here: a single fact is kept so later years can give it meaning.
        var newObservations = 0;
        var contributorBackfills = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var contributorDiagnosticObservations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var contributorDiagnosticWorks = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
#endif

        static void Add(Dictionary<string, double> map, string? key, double value = 1.0d)
        {
            var normalized = (key ?? string.Empty).Trim();
            if (normalized.Length == 0) return;
            map[normalized] = map.TryGetValue(normalized, out var current) ? current + value : value;
        }

        // Restore historical genre contributions only when the current observation
        // can be matched to its exact saved per-observation ledger. Other learned
        // axes, counts, identifiers and untraceable older preferences are untouched.
        var reconciledGenres = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var deferredGenreReconciliations = 0;
#endif
        var reconciledWorks = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var deferredWorkReconciliations = 0;
#endif
        var processedObservationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in observationRows)
        {
            if (string.IsNullOrWhiteSpace(observation.ObservationId))
                continue;

            if (!processedObservationIds.Add(observation.ObservationId)) continue;
            var isNewBaseObservation = observation.HasBaseLearningAxis && seen.Add(observation.ObservationId);
            // A legacy receipt may receive rule provenance only from this exact,
            // independently checked Work/service observation. Never infer it from
            // the current rule's title or a reused reservation identifier.
            if (!isNewBaseObservation && !string.IsNullOrWhiteSpace(observation.EvidenceCohortKey)
                && baseEvidenceLedger.TryGetValue(observation.ObservationId, out var previousReceipt)
                && string.IsNullOrWhiteSpace(previousReceipt.EvidenceCohortKey)
                && string.Equals(previousReceipt.WorkKey, observation.WorkKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(previousReceipt.ServiceKey, observation.ServiceKey, StringComparison.OrdinalIgnoreCase))
            {
                baseEvidenceLedger[observation.ObservationId] = previousReceipt with
                {
                    EvidenceCohortKey = observation.EvidenceCohortKey,
                    CohortScale = 1.0d
                };
                cohortProvenanceBackfills++;
            }
            var contributorRows = observation.Contributors ?? Array.Empty<AIrhythmContributorObservation>();
            var uniqueContributors = new List<AIrhythmContributorObservation>(Math.Min(contributorRows.Count, 8));
            var contributorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < contributorRows.Count; i++)
            {
                var contributor = contributorRows[i];
                if (string.IsNullOrWhiteSpace(contributor.Key)
                    || contributor.Weight <= 0.0d
                    || !contributorKeys.Add(contributor.Key))
                    continue;
                uniqueContributors.Add(contributor);
            }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            foreach (var contributor in uniqueContributors)
            {
                contributorDiagnosticObservations[contributor.Key] = contributorDiagnosticObservations.TryGetValue(contributor.Key, out var currentCount)
                    ? currentCount + 1
                    : 1;
                if (!contributorDiagnosticWorks.TryGetValue(contributor.Key, out var worksForContributor))
                {
                    worksForContributor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    contributorDiagnosticWorks[contributor.Key] = worksForContributor;
                }
                if (!string.IsNullOrWhiteSpace(observation.WorkKey))
                    worksForContributor.Add(observation.WorkKey);
            }
#endif
            var newContributorRows = new List<AIrhythmContributorObservation>(uniqueContributors.Count);
            foreach (var contributor in uniqueContributors)
            {
                var contributorSeenId = $"observation:{observation.ObservationId}|{contributor.Key}";
                if (contributorSeen.Contains(contributorSeenId)
                    && !contributorFactWorkKeys.ContainsKey(contributorSeenId)
                    && !string.IsNullOrWhiteSpace(observation.WorkKey))
                {
                    contributorFactWorkKeys[contributorSeenId] = observation.WorkKey;
                    contributorProvenanceAdded++;
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (contributorSeen.Contains(contributorSeenId) && contributorFactWorkKeys.TryGetValue(contributorSeenId, out var reusedWork)
                    && string.Equals(reusedWork, observation.WorkKey, StringComparison.OrdinalIgnoreCase))
                    contributorProvenanceReused++;
#endif
                if (contributorSeen.Add(contributorSeenId))
                    newContributorRows.Add(contributor);
                else if (!contributorEvidenceLedger.ContainsKey(contributorSeenId)
                    && contributorFactWorkKeys.TryGetValue(contributorSeenId, out var priorContributorWork)
                    && string.Equals(priorContributorWork, observation.WorkKey, StringComparison.OrdinalIgnoreCase))
                {
                    // Prior versions persisted contributor receipts without their
                    // credited coefficients. Exact same-work observations may recover
                    // the coefficient, but never retroactively invent a different fact.
                    contributorEvidenceLedger[contributorSeenId] = new AIrhythmContributorEvidenceReceipt(
                        Math.Clamp(contributor.Weight, 0.05d, 1.0d), 1.0d);
                    cohortProvenanceBackfills++;
                }
            }

            var isNewContributorObservation = newContributorRows.Count > 0;
            // Re-key a historical Work receipt only when the same observation, service and
            // independently corroborated canonical alias agree. A verified non-empty local key
            // is the sole destination for both the base receipt and contributor provenance.
            var verifiedObservationWorkKey = observation.WorkKey;
            if (!isNewBaseObservation && seen.Contains(observation.ObservationId)
                && observation.LearnWork
                && !string.IsNullOrWhiteSpace(verifiedObservationWorkKey)
                && observation.ObservationId.StartsWith("reservation:", StringComparison.Ordinal)
                && baseEvidenceLedger.TryGetValue(observation.ObservationId, out var originalWork)
                && originalWork.Work > 0
                && !string.IsNullOrWhiteSpace(originalWork.WorkKey)
                && !string.IsNullOrWhiteSpace(originalWork.ServiceKey)
                && string.Equals(originalWork.ServiceKey, observation.ServiceKey, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(originalWork.WorkKey, verifiedObservationWorkKey, StringComparison.OrdinalIgnoreCase)
                && verifiedWorkAliases is not null
                && verifiedWorkAliases.TryGetValue($"{originalWork.ServiceKey}|{originalWork.WorkKey}", out var verifiedCanonical)
                && string.Equals(verifiedCanonical, verifiedObservationWorkKey, StringComparison.OrdinalIgnoreCase))
            {
                if (work.TryGetValue(originalWork.WorkKey, out var credited)
                    && credited + 0.0000001d >= originalWork.Work)
                {
                    SubtractLearnedCredit(work, originalWork.WorkKey, originalWork.Work);
                    Add(work, verifiedObservationWorkKey, originalWork.Work);
                    baseEvidenceLedger[observation.ObservationId] = originalWork with { WorkKey = verifiedObservationWorkKey };
                    var contributorPrefix = $"observation:{observation.ObservationId}|";
                    foreach (var factId in contributorFactWorkKeys.Keys.Where(x =>
                                 x.StartsWith(contributorPrefix, StringComparison.Ordinal)).ToArray())
                    {
                        if (string.Equals(contributorFactWorkKeys[factId], originalWork.WorkKey,
                                StringComparison.OrdinalIgnoreCase))
                            contributorFactWorkKeys[factId] = verifiedObservationWorkKey;
                    }
                    reconciledWorks++;
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                else deferredWorkReconciliations++;
#endif
            }
            if (!isNewBaseObservation && seen.Contains(observation.ObservationId)
                && observation.ReconcileGenreEvidence && observation.LearnGenre
                && observation.ObservationId.StartsWith("reservation:", StringComparison.Ordinal)
                && baseEvidenceLedger.TryGetValue(observation.ObservationId, out var original)
                && original.Genre > 0
                && !string.IsNullOrWhiteSpace(original.ServiceKey)
                && !string.IsNullOrWhiteSpace(observation.ServiceKey)
                && string.Equals(original.WorkKey, observation.WorkKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(original.ServiceKey, observation.ServiceKey, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(original.GenreKey, observation.GenreKey, StringComparison.OrdinalIgnoreCase))
            {
                // A partial or inconsistent aggregate is not a license to
                // subtract someone else's learning evidence.
                if (string.IsNullOrWhiteSpace(original.GenreKey)
                    || (genre.TryGetValue(original.GenreKey, out var credited)
                        && credited + 0.0000001d >= original.Genre))
                {
                    if (!string.IsNullOrWhiteSpace(original.GenreKey))
                        SubtractLearnedCredit(genre, original.GenreKey, original.Genre);
                    var replacementGenre = (observation.GenreKey ?? string.Empty).Trim();
                    if (replacementGenre.Length > 0)
                        Add(genre, replacementGenre, original.Genre);
                    baseEvidenceLedger[observation.ObservationId] = original with
                    {
                        GenreKey = replacementGenre,
                        // Keep the original credited weight while suspended so
                        // later verified evidence can restore that very credit.
                        Genre = original.Genre
                    };
                    reconciledGenres++;
                }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                else deferredGenreReconciliations++;
#endif
            }
            if (!isNewBaseObservation && !isNewContributorObservation)
                continue;

            if (isNewBaseObservation)
            {
                // 推薦・学習 — Retain exact, deduplicated term identities and the credited hour in the immutable fact ledger.
                // A coefficient alone cannot reconstruct a score.
                var creditedTerms = new List<string>(16);
                if (observation.LearnTerms)
                {
                    var termKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var rawTerm in observation.Terms)
                    {
                        var term = (rawTerm ?? string.Empty).Trim();
                        if (term.Length == 0 || !termKeys.Add(term)) continue;
                        creditedTerms.Add(term);
                        if (creditedTerms.Count == 16) break;
                    }
                }
                var creditedHour = observation.LearnHour && observation.Hour is int h && h is >= 0 and <= 23
                    ? h.ToString(CultureInfo.InvariantCulture) : string.Empty;
                baseEvidenceLedger[observation.ObservationId] = new AIrhythmBaseEvidenceLedgerEntry(
                    observation.LearnWork ? observation.WorkEvidenceWeight : 0,
                    observation.LearnGenre ? observation.GenreEvidenceWeight : 0,
                    observation.LearnTerms ? observation.TermsEvidenceWeight : 0,
                    observation.LearnService ? observation.ServiceEvidenceWeight : 0,
                    observation.LearnHour ? observation.HourEvidenceWeight : 0,
                    observation.WorkKey ?? string.Empty,
                    observation.GenreKey ?? string.Empty,
                    observation.ServiceKey ?? string.Empty,
                    creditedTerms.ToArray(), creditedHour,
                    observation.EvidenceCohortKey, 1.0d);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                ledgerNewEntries++;
#endif
                if (observation.LearnWork) Add(work, observation.WorkKey, observation.WorkEvidenceWeight);
                if (observation.LearnGenre) Add(genre, observation.GenreKey, observation.GenreEvidenceWeight);
                if (observation.LearnService) Add(service, observation.ServiceKey, observation.ServiceEvidenceWeight);
                if (creditedHour.Length > 0)
                    Add(hour, creditedHour, observation.HourEvidenceWeight);
                foreach (var token in creditedTerms)
                    Add(terms, token, observation.TermsEvidenceWeight);
                observationCount++;
                newObservations++;
            }

            if (isNewContributorObservation)
            {
                foreach (var contributor in newContributorRows)
                {
                    var credit = Math.Clamp(contributor.Weight, 0.05d, 1.0d);
                    Add(contributors, contributor.Key, credit);
                    var factId = $"observation:{observation.ObservationId}|{contributor.Key}";
                    contributorEvidenceLedger[factId] = new AIrhythmContributorEvidenceReceipt(credit, 1.0d);
                    if (!string.IsNullOrWhiteSpace(observation.WorkKey) && !contributorFactWorkKeys.ContainsKey(factId))
                    {
                        contributorFactWorkKeys[factId] = observation.WorkKey;
                        contributorProvenanceAdded++;
                    }
                }
                contributorBackfills++;
            }
        }

        // Canonical cohort projection: old individual facts remain durable and
        // auditable, but one automatic rule contributes only a weak total vote.
        // Rebalance every affected receipt when the rule yields another airing.
        // The original coefficient is always receipt.Weight / receipt.CohortScale.
        var rebalancedReceipts = 0;
        var rebalancedContributorReceipts = 0;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var deferredCohortReceipts = 0;
#endif
        foreach (var cohort in baseEvidenceLedger
            .Where(x => !string.IsNullOrWhiteSpace(x.Value.EvidenceCohortKey))
            .GroupBy(x => x.Value.EvidenceCohortKey, StringComparer.Ordinal))
        {
            var targetScale = AIrhythmPreferenceOriginPolicy.AutomatedRuleIntentWeight / cohort.Count();
            foreach (var (observationId, receipt) in cohort.ToArray())
            {
                var oldScale = receipt.CohortScale;
                if (oldScale <= 0.0d || !double.IsFinite(oldScale))
                {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    deferredCohortReceipts++;
#endif
                    continue;
                }
                if (Math.Abs(oldScale - targetScale) > 0.0000000001d)
                {
                    var ratio = targetScale / oldScale;
                    var delta = ratio - 1.0d;
                    bool CanApply(Dictionary<string, double> map, string key, double oldWeight)
                        => oldWeight <= 0.0d || string.IsNullOrWhiteSpace(key)
                            || (map.TryGetValue(key, out var available)
                                && available + 0.0000001d >= -oldWeight * delta);
                    if ((receipt.Terms > 0 && receipt.TermKeys is null)
                        || (receipt.Hour > 0 && string.IsNullOrWhiteSpace(receipt.HourKey))
                        || !CanApply(work, receipt.WorkKey, receipt.Work)
                        || !CanApply(genre, receipt.GenreKey, receipt.Genre)
                        || !CanApply(service, receipt.ServiceKey, receipt.Service)
                        || !CanApply(hour, receipt.HourKey, receipt.Hour)
                        || (receipt.TermKeys is not null && receipt.TermKeys.Any(k => !CanApply(terms, k, receipt.Terms))))
                    {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        deferredCohortReceipts++;
#endif
                        continue;
                    }
                    void Move(Dictionary<string, double> map, string key, double oldWeight)
                    {
                        var shift = oldWeight * delta;
                        if (shift < 0.0d) SubtractLearnedCredit(map, key, -shift);
                        else if (shift > 0.0d) Add(map, key, shift);
                    }
                    Move(work, receipt.WorkKey, receipt.Work);
                    Move(genre, receipt.GenreKey, receipt.Genre);
                    Move(service, receipt.ServiceKey, receipt.Service);
                    Move(hour, receipt.HourKey, receipt.Hour);
                    if (receipt.TermKeys is not null)
                        foreach (var termKey in receipt.TermKeys) Move(terms, termKey, receipt.Terms);
                    baseEvidenceLedger[observationId] = receipt with
                    {
                        Work = receipt.Work * ratio,
                        Genre = receipt.Genre * ratio,
                        Terms = receipt.Terms * ratio,
                        Service = receipt.Service * ratio,
                        Hour = receipt.Hour * ratio,
                        CohortScale = targetScale
                    };
                    rebalancedReceipts++;
                }
                var prefix = $"observation:{observationId}|";
                foreach (var factId in contributorEvidenceLedger.Keys.Where(x =>
                             x.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                {
                    var credited = contributorEvidenceLedger[factId];
                    if (credited.CohortScale <= 0.0d || !double.IsFinite(credited.CohortScale)) continue;
                    var contributorKey = factId[prefix.Length..];
                    var contributorRatio = targetScale / credited.CohortScale;
                    if (Math.Abs(1.0d - contributorRatio) < 0.0000000001d) continue;
                    var contributionShift = credited.Weight * (contributorRatio - 1.0d);
                    if (contributionShift < 0.0d
                        && (!contributors.TryGetValue(contributorKey, out var creditedTotal)
                            || creditedTotal + 0.0000001d < -contributionShift))
                    {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                        deferredCohortReceipts++;
#endif
                        continue;
                    }
                    if (contributionShift < 0.0d)
                        SubtractLearnedCredit(contributors, contributorKey, -contributionShift);
                    else if (contributionShift > 0.0d)
                        Add(contributors, contributorKey, contributionShift);
                    contributorEvidenceLedger[factId] = new AIrhythmContributorEvidenceReceipt(
                        credited.Weight * contributorRatio, targetScale);
                    rebalancedContributorReceipts++;
                }
            }
        }
        // Unprovenanced historical facts retain their former count. All known
        // automated contributions use their *credited* fractional cohort scales.
        var effectiveObservationCount = Math.Max(0L, observationCount - baseEvidenceLedger.Count)
            + baseEvidenceLedger.Values.Sum(x => string.IsNullOrWhiteSpace(x.EvidenceCohortKey)
                ? 1.0d : x.CohortScale);

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAfterObserve = GC.GetAllocatedBytesForCurrentThread();
        WriteDeveloperLog($"USER_MODEL_COHORT_BALANCE distinctAutomaticRules={baseEvidenceLedger.Values.Where(x => !string.IsNullOrWhiteSpace(x.EvidenceCohortKey)).Select(x => x.EvidenceCohortKey).Distinct(StringComparer.Ordinal).Count()} balancedReceipts={rebalancedReceipts} balancedContributorReceipts={rebalancedContributorReceipts} deferredReceipts={deferredCohortReceipts} provenanceBackfills={cohortProvenanceBackfills} rawObservations={observationCount} effectiveObservations={effectiveObservationCount:0.000} policy=one_rule_one_weak_intent durableReceipts=True");
#endif
        var next = new AIrhythmLearnedUserModelState(
            LearnedUserModelSchemaVersion,
            observationCount,
            newObservations > 0 || contributorBackfills > 0 || contributorProvenanceAdded > 0
                || bookingEvidenceChanged || reconciledGenres > 0 || reconciledWorks > 0
                || rebalancedReceipts > 0 || rebalancedContributorReceipts > 0 || cohortProvenanceBackfills > 0
                    ? DateTimeOffset.Now : state.UpdatedAt,
            seen.ToArray(),
            work,
            genre,
            terms,
            service,
            hour,
            contributors,
            contributorSeen.ToArray(),
            ContributorLogicVersion,
            BasePreferenceLogicVersion,
            contributorFactWorkKeys,
            baseEvidenceLedger,
            contributorEvidenceLedger)
        {
            EffectiveEvidenceCount = effectiveObservationCount
        };

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var baseLedgerReadback = "not_required";
        var baseLedgerIncomplete = baseEvidenceLedger.Values.Count(e =>
            (e.Terms > 0 && e.TermKeys is null) || (e.Hour > 0 && string.IsNullOrWhiteSpace(e.HourKey)));
#endif
        if (context is not null && mayPersistUserModel && authority is not null && IsCurrentReservationEvidence(authority)
            && (newObservations > 0 || contributorBackfills > 0 || contributorProvenanceAdded > 0
                || bookingEvidenceChanged || reconciledGenres > 0 || reconciledWorks > 0
                || rebalancedReceipts > 0 || rebalancedContributorReceipts > 0 || cohortProvenanceBackfills > 0))
        {
            try
            {
                var json = JsonSerializer.Serialize(next, JsonOptions);
                var written = context.Storage.Set(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey, json,
                    expectedRevision: observedUserModelRevision);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                storedContributorSaveStatus = written.Succeeded ? "succeeded" : "failed";
                if (written.Succeeded && ledgerNewEntries > 0)
                {
                    try
                    {
                        // Host連携 — A successful Set returns the committed entry, including its value and revision. Verify that
                        // response instead of immediately repeating a potentially large Get and allocating a second model-size
                        // payload. If a Host implementation does not return the value, retain an actual Get/readback fallback
                        // instead of silently weakening verification.
                        var committedJson = written.Value?.Value?.ToString();
                        if (committedJson is not null)
                            baseLedgerReadback = string.Equals(json, committedJson, StringComparison.Ordinal)
                                ? "write_response_matched" : "write_response_mismatch";
                        else
                        {
                            var readback = context.Storage.Get(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey);
                            var readbackJson = readback.Succeeded ? readback.Value?.Value?.ToString() : null;
                            baseLedgerReadback = string.Equals(json, readbackJson, StringComparison.Ordinal)
                                ? "readback_matched" : "readback_mismatch";
                        }
                    }
                    catch (Exception readbackError)
                    {
                        baseLedgerReadback = "exception_" + readbackError.GetType().Name;
                    }
                }
                else if (!written.Succeeded && ledgerNewEntries > 0)
                    baseLedgerReadback = "write_failed";
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (!written.Succeeded)
                    WriteDeveloperLog($"USER_MODEL_MEMORY result=SAVE_ERROR newObservations={newObservations} contributorBackfills={contributorBackfills} loadedObservations={loadedObservations}");
#endif
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
#else
            catch (Exception)
#endif
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                storedContributorSaveStatus = "exception";
                WriteDeveloperLog($"USER_MODEL_MEMORY result=SAVE_ERROR type={ex.GetType().Name} newObservations={newObservations} contributorBackfills={contributorBackfills} loadedObservations={loadedObservations}");
#endif
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        else if (!mayPersistUserModel && (newObservations > 0 || contributorBackfills > 0 || contributorProvenanceAdded > 0 || bookingEvidenceChanged))
        {
            storedContributorSaveStatus = "blocked_unreadable_store";
            WriteDeveloperLog("USER_MODEL_MEMORY result=SAVE_BLOCKED reason=stored_model_unreadable_or_incompatible action=preserve_original_data");
        }
#endif

        // The same scoring exclusion is used by Developer diagnostics and the recommendation projection.
        // Stored observations remain untouched; no second diagnostic-specific eligibility rules.
        var quarantinedKeys = contributors.Keys.Where(IsStructurallyAmbiguousPersistedContributor).ToArray();
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAfterPersistence = GC.GetAllocatedBytesForCurrentThread();
        var maturity = effectiveObservationCount <= 0 ? 0.0d : effectiveObservationCount / (effectiveObservationCount + 100.0d);
        WriteDeveloperLog($"USER_MODEL_BASE_EVIDENCE_LEDGER result=OBSERVED persistedEntries={baseEvidenceLedger.Count} addedThisRun={ledgerNewEntries} legacyWithoutPerFactProvenance={Math.Max(0L, observationCount - baseEvidenceLedger.Count)} incompleteLegacyLedgerEntries={baseLedgerIncomplete} saveStatus={storedContributorSaveStatus} immediateReadback={baseLedgerReadback} termIdentity=exact_deduplicated_first16 hourIdentity=credited_hour policy=preserve_historical_aggregate_no_inferred_reweighting futureRecalibration=ledger_only storageMutation=conditional_current_evidence");
        WriteDeveloperLog($"USER_MODEL_GENRE_RECONCILIATION corrected={reconciledGenres} deferred={deferredGenreReconciliations} verifiedPerObservationLedgerOnly=True legacyWithoutLedgerPreserved=True storageMutation=conditional");
        WriteDeveloperLog($"USER_MODEL_WORK_RECONCILIATION corrected={reconciledWorks} deferred={deferredWorkReconciliations} evidence=same_service_confirmed_alias verifiedPerObservationLedgerOnly=True legacyWithoutLedgerPreserved=True storageMutation=conditional");
        WriteDeveloperLog($"USER_MODEL_MEMORY result=OK loadedObservations={loadedObservations} storedObservations={observationCount} newObservations={newObservations} contributorBackfills={contributorBackfills} works={work.Count} genres={genre.Count} terms={terms.Count} services={service.Count} hours={hour.Count} contributors={contributors.Count} maturity={maturity:0.000} effectiveObservations={effectiveObservationCount:0.000} source=cohort_balanced_behavior automaticReservationLearning=one_rule_one_weak_intent searchCastContributorLearning=originating_rule_only repeatedRuleEpisodes=durable_facts_not_independent_preferences programTimeSlotLearning=zero notConditionLearning=zero renderingDoesNotTeach=True titleSpecificRules=False productionScoreMutation=True discoveryMutation=True");

        static (string Source, string Role, string Entity) ContributorDiagnosticIdentity(string key)
        {
            if (key.StartsWith("tracked|", StringComparison.OrdinalIgnoreCase))
                return ("SearchCast", "tracked", key["tracked|".Length..]);
            var separator = key.IndexOf('|');
            return separator <= 0 || separator >= key.Length - 1
                ? ("metadata", "unknown", key)
                : ("metadata", key[..separator], key[(separator + 1)..]);
        }

        static string ContributorDiagnosticToken(string value)
            => (value ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Replace('|', '/')
                .Trim();

        AIrhythmRecommendationEngine.LogContributorExtractionDiagnostics();
        var maxContributorWeight = contributors.Values.DefaultIfEmpty(0.0d).Max();
        var trackedContributors = contributors.Keys.Count(x => x.StartsWith("tracked|", StringComparison.OrdinalIgnoreCase));
        var metadataContributors = Math.Max(0, contributors.Count - trackedContributors);
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_SUMMARY total={contributors.Count} tracked={trackedContributors} metadata={metadataContributors} maxWeight={maxContributorWeight:0.000} scoringEligible={contributors.Count - quarantinedKeys.Length} diagnostics=top_weighted_role_aware provenance=searchcast_or_labeled_extendeditems metadataGate=shared_evidence_gate negativeFromMissing=False titleSpecificRules=False");

        // 保存・読込 — The saved contributor weight aggregates historical observation facts; we cannot infer all-time
        // distinct works from current-snapshot WorkKey alone. This diagnostic explicitly limits its
        // concentration assessment to currently available observations.
        var snapshotContributorPairs = contributorDiagnosticObservations.Count;
        var snapshotRepeatedSingleWork = contributorDiagnosticObservations.Count(x =>
            x.Value > 1 && contributorDiagnosticWorks.TryGetValue(x.Key, out var works) && works.Count == 1);
        var snapshotNoWorkIdentity = contributorDiagnosticObservations.Count(x =>
            !contributorDiagnosticWorks.TryGetValue(x.Key, out var works) || works.Count == 0);
        var snapshotRepeatedObservations = contributorDiagnosticObservations
            .Where(x => x.Value > 1 && contributorDiagnosticWorks.TryGetValue(x.Key, out var works) && works.Count == 1)
            .Sum(x => x.Value);
        var snapshotTotalContributorObservations = contributorDiagnosticObservations.Values.Sum();
        var snapshotMultipleWorks = contributorDiagnosticWorks.Count(x => x.Value.Count > 1);
        var persistedKnownFactCount = contributorSeen.Count(contributorFactWorkKeys.ContainsKey);
        var persistedUnknownFactCount = Math.Max(0, contributorSeen.Count - persistedKnownFactCount);
        var knownContributorWorks = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var contributorSuffixIndex = BuildContributorFactSuffixIndex(contributors.Keys);
        foreach (var (factId, workKey) in contributorFactWorkKeys)
        {
            if (!contributorSeen.Contains(factId) || string.IsNullOrWhiteSpace(workKey)) continue;
            var key = FindContributorFactSuffix(factId, contributorSuffixIndex);
            if (key is null) continue;
            if (!knownContributorWorks.TryGetValue(key, out var uniqueWorks))
                knownContributorWorks[key] = uniqueWorks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            uniqueWorks.Add(workKey);
        }
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_PROVENANCE_PERSISTENCE result=OBSERVED loadedMappings={loadedContributorMappings} loadedFactIds={loadedContributorFactIds} reusedMappings={contributorProvenanceReused} newlyMapped={contributorProvenanceAdded} workingMappings={contributorFactWorkKeys.Count} saveStatus={storedContributorSaveStatus} verifiedOnRestart={(loadedContributorMappings > 0 && contributorProvenanceReused > 0 ? "observed" : "not_yet_observed")} persistedReadback=next_plugin_start_required historicalUnknownPreserved=True scoringMutation=False");
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_WORK_PROVENANCE result=OBSERVED knownFacts={persistedKnownFactCount} unknownHistoricalFacts={persistedUnknownFactCount} knownContributors={knownContributorWorks.Count} knownDistinctContributorWorkPairs={knownContributorWorks.Sum(x => x.Value.Count)} currentRunNewMappings={contributorProvenanceAdded} coverage=partial_if_unknown scoringMutation=False inferenceFromMissing=False");
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_PROVENANCE result=OBSERVED snapshotContributorObservations={snapshotTotalContributorObservations} repeatedSingleWorkObservations={snapshotRepeatedObservations} multipleWorkContributors={snapshotMultipleWorks} scope=current_snapshot_only persistedFactsHaveWorkProvenance=partial historicalDistinctWorks=partial_known_only unit=contributor_observation_pairs storageMutation=False scoreMutation=False");
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_CONCENTRATION result=OBSERVED snapshotContributors={snapshotContributorPairs} repeatedSingleWork={snapshotRepeatedSingleWork} missingWorkIdentity={snapshotNoWorkIdentity} persistedContributorCount={contributors.Count} metric=current_snapshot_observations_per_distinct_work historicalDistinctWorks=unavailable scoringMutation=False storageMutation=False");

        var contributorRank = 0;
        foreach (var contributor in contributors
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(24))
        {
            contributorRank++;
            var identity = ContributorDiagnosticIdentity(contributor.Key);
            var currentSnapshotObservations = contributorDiagnosticObservations.TryGetValue(contributor.Key, out var observedCount) ? observedCount : 0;
            var currentSnapshotDistinctWorks = contributorDiagnosticWorks.TryGetValue(contributor.Key, out var observedWorks) ? observedWorks.Count : 0;
            var contributorSeenSuffix = "|" + contributor.Key;
            var persistedFacts = contributorSeen.Count(x => x.EndsWith(contributorSeenSuffix, StringComparison.OrdinalIgnoreCase));
            var strength = maxContributorWeight <= 0.0d ? 0.0d : Math.Clamp(contributor.Value / maxContributorWeight, 0.0d, 1.0d);
            WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_SAMPLE rank={contributorRank} entity={ContributorDiagnosticToken(identity.Entity)} role={identity.Role} source={identity.Source} weight={contributor.Value:0.000} strength={strength:0.000} persistedFacts={persistedFacts} currentSnapshotObservations={currentSnapshotObservations} currentSnapshotDistinctWorks={currentSnapshotDistinctWorks} currentSnapshotObservationsPerWork={(currentSnapshotDistinctWorks == 0 ? 0.0d : (double)currentSnapshotObservations / currentSnapshotDistinctWorks):0.000} historicalDistinctWorks=unavailable persisted=True scoringAxis={(quarantinedKeys.Contains(contributor.Key, StringComparer.OrdinalIgnoreCase) ? "excluded" : "contributor")} noNegativeFromAbsence=True diagnosticsScope=persisted_fact_count_plus_current_snapshot_work_span");
        }
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAfterDiagnostics = GC.GetAllocatedBytesForCurrentThread();
#endif
        // 推薦・学習 — Retain saved observations intact; exclude structurally ambiguous contributor keys from scoring
        // without migration or person-specific inference.
        var scoringContributors = CopyMap(contributors);
        foreach (var key in quarantinedKeys)
            scoringContributors.Remove(key);

        // 保存・読込 — Score-only calibration. Unknown historical facts and their weight are preserved: only
        // explicitly mapped fact IDs can be grouped by Work. The first independent Work retains its full credit;
        // later observations of that SAME Work contribute with diminishing returns. Additional distinct Works
        // retain a full first credit. Never apply an inference about a missing Work, and never persist the
        // projection.
        var mappedFactsByContributor = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var scoringSuffixIndex = BuildContributorFactSuffixIndex(scoringContributors.Keys);
        foreach (var factId in contributorSeen)
        {
            if (!contributorFactWorkKeys.TryGetValue(factId, out var workKey) || string.IsNullOrWhiteSpace(workKey))
                continue;
            var contributorKey = FindContributorFactSuffix(factId, scoringSuffixIndex);
            if (contributorKey is null) continue;
            if (!mappedFactsByContributor.TryGetValue(contributorKey, out var byWork))
                mappedFactsByContributor[contributorKey] = byWork = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            byWork[workKey] = byWork.TryGetValue(workKey, out var count) ? count + 1 : 1;
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        // 推薦・学習 — Score comparisons use the shared provenance boundary.
        var preCalibrationContributorWeights = CopyMap(scoringContributors);
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var calibratedContributors = 0;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var knownObservationCreditReduction = 0.0d;
#endif
        foreach (var (contributorKey, byWork) in mappedFactsByContributor)
        {
            // 処理条件 — Each mapped contributor fact currently contributes at most 1 to stored weight. With partial
            // provenance, never reduce by more than its provably mapped excess.
            var knownCount = byWork.Values.Sum();
            if (contributorKey.StartsWith("tracked|", StringComparison.OrdinalIgnoreCase)
                || knownCount <= byWork.Count || !scoringContributors.TryGetValue(contributorKey, out var originalWeight))
                continue;
            var adjustedKnownCredit = byWork.Values.Sum(count => 1.0d + Math.Log2(count));
            var reduction = Math.Min(Math.Max(0.0d, originalWeight - 1.0d), Math.Max(0.0d, knownCount - adjustedKnownCredit));
            if (reduction <= 0.0d) continue;
            scoringContributors[contributorKey] = originalWeight - reduction;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            knownObservationCreditReduction += reduction;
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            calibratedContributors++;
#endif
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_WORK_CALIBRATION result=APPLIED mappedContributors={mappedFactsByContributor.Count} multiWorkContributors={mappedFactsByContributor.Count(x => x.Value.Count > 1)} calibratedContributors={calibratedContributors} knownObservationCreditReduction={knownObservationCreditReduction:0.000} unmappedHistoricalFactsPreserved=True explicitTrackedIntentUnchanged=True storageMutation=False scoreMutation=True model=per_work_log_diminishing_known_only");
        WriteDeveloperLog($"USER_MODEL_CONTRIBUTOR_LEGACY_QUARANTINE result=APPLIED candidates={contributors.Count} quarantined={quarantinedKeys.Length} retained={scoringContributors.Count} storageMutation=False observationDeletion=False scope=scoring_only revalidation=shared_contributor_identity_policy");
#endif
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var userModelAfterProjection = GC.GetAllocatedBytesForCurrentThread();
        WriteDeveloperLog($"USER_MODEL_ALLOCATION_DETAIL loadBytes={userModelAfterLoad - userModelAllocStart} observationBytes={userModelAfterObserve - userModelAfterLoad} persistenceBytes={userModelAfterPersistence - userModelAfterObserve} diagnosticsBytes={userModelAfterDiagnostics - userModelAfterPersistence} projectionBytes={userModelAfterProjection - userModelAfterDiagnostics} accountedBytes={userModelAfterProjection - userModelAllocStart} scope=current_thread_exact noExtraStorageReads=True storageSchema=additive_airing_origins");
#endif
        return next with
        {
            ContributorWeights = scoringContributors,
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            PreCalibrationContributorWeights = preCalibrationContributorWeights
#endif
        };
    }

    public static IReadOnlyList<AIrhythmInterestSignal> GetInterestSignals()
        => LoadInterestSignals(requireResolvedIdentity: true);

    public static AIrhythmSaveResult RecordInterestSignal(AIrhythmRuntimeSnapshot snapshot, string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 512)
            return new(false, "追加対象を確認できませんでした。");
        var selected = snapshot.Events.FirstOrDefault(x => string.Equals(x.EventId, eventId, StringComparison.Ordinal));
        if (selected is null)
            return new(false, "追加対象を確認できませんでした。");
        var identityContext = AIrhythmRecommendationEngine.BuildEvidenceIdentityContext(snapshot);
        var series = AIrhythmRecommendationEngine.CanonicalWorkKey(selected, identityContext);
        if (series.Length == 0 || !ServiceIdentityOf(selected).IsValid)
            return new(false, "追加対象を確認できませんでした。");
        var current = GetInterestSignals();
        if (current.Any(x => string.Equals(x.SeriesKey, series, StringComparison.OrdinalIgnoreCase)
            && ServiceIdentityOf(x) == ServiceIdentityOf(selected)))
            return new(true, string.Empty, Changed: false);
        var signal = new AIrhythmInterestSignal(
            selected.EventId, series, selected.Genre ?? string.Empty, selected.ServiceName, DateTimeOffset.Now,
            selected.NetworkId, selected.TransportStreamId, selected.ServiceId,
            AIrhythmRecommendationEngine.ContributorKeysForInterest(selected));
        var preserved = LoadInterestSignals(requireResolvedIdentity: false);
        var next = new[] { signal }.Concat(preserved).Take(24).ToArray();
        return SaveInterestSignals(next)
            ? new(true, string.Empty, Changed: true)
            : new(false, "『気になる』を保存できませんでした。");
    }

    public static AIrhythmSaveResult RemoveInterestSignal(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 512)
            return new(false, "解除対象を確認できませんでした。");
        var current = LoadInterestSignals(requireResolvedIdentity: false);
        var next = current.Where(x => !string.Equals(x.EventId, eventId, StringComparison.Ordinal)).ToArray();
        if (next.Length == current.Count)
            return new(true, string.Empty, Changed: false);
        return SaveInterestSignals(next)
            ? new(true, string.Empty, Changed: true)
            : new(false, "『気になる』を解除できませんでした。");
    }

    private static bool SaveInterestSignals(IReadOnlyList<AIrhythmInterestSignal> values)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null) return false;
        try
        {
            var json = JsonSerializer.Serialize(values.Take(24).ToArray(), JsonOptions);
            var result = context.Storage.Set("rhythmSearch", "interestSignals", json, expectedRevision: null);
            if (result.Succeeded) Invalidate("InterestSignalChanged");
            return result.Succeeded;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeStoredRhythmSearch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        try
        {
            var normalized = value.Normalize(NormalizationForm.FormKC).Trim();
            if (normalized.Length == 0
                || normalized.Length > 160
                || normalized.Any(ch =>
                {
                    var category = CharUnicodeInfo.GetUnicodeCategory(ch);
                    return char.IsControl(ch)
                        || category is UnicodeCategory.Format
                            or UnicodeCategory.Surrogate
                            or UnicodeCategory.PrivateUse
                            or UnicodeCategory.OtherNotAssigned;
                }))
                return string.Empty;
            if (normalized.Contains('<') || normalized.Contains('>'))
                return string.Empty;
            if (ContainsAny(normalized, "javascript:", "vbscript:", "data:", "srcdoc=", "<script", "onload=", "onclick=", "onerror=", "onmouseover="))
                return string.Empty;
            return normalized;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static bool IsUsefulReservation(TvAirReservationDto item)
    {
        if (!IsExistingReservation(item) || !AIrhythmPreferenceOriginPolicy.AllowsReservation(item)
            || !item.IsEnabled || item.HasConflict || string.IsNullOrWhiteSpace(item.ProgramTitle))
            return false;
        var state = $"{item.Status} {item.Source} {item.Route}";
        return !ContainsAny(state, "cancel", "disabled", "removed", "取消", "無効", "削除");
    }

    private static bool NormalizationModelContentChanged<T>(
        IReadOnlyDictionary<string, T> before,
        IReadOnlyDictionary<string, T> after)
    {
        if (before.Count != after.Count)
            return true;
        foreach (var item in before)
        {
            if (!after.TryGetValue(item.Key, out var value)
                || !EqualityComparer<T>.Default.Equals(item.Value, value))
                return true;
        }
        return false;
    }

}
