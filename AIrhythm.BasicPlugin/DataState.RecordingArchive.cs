namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    private const string ArchiveNamespace = "recordingArchiveV1";
    private static ITvAirPluginRuntimeContext? _archiveCleanupContext;
    private const string ArchiveHead = "head";
    // The head is the only commit point. Until Ready, no staged data is visible.
    // Ready is a redo record retained until every affected month verifies.
    private sealed record ArchiveState(string? Cursor = null, string? Generation = null,
        string? Batch = null, int Pages = 0, bool Rebuild = true, bool Ready = false);
    private sealed record ArchivePage(string? Previous, string Next, string Generation,
        TvAirRecordingHistoryDto[] Rows);

    private static TvAirRecordingHistoryDto ArchiveRow(TvAirRecordingArchiveItem item)
    {
        var r = item.Result;
        if (!r.ResultFinalized || string.IsNullOrWhiteSpace(r.ReservationId) || (r.ScheduledStartTime == default && !r.ActualStartTime.HasValue))
            throw new InvalidOperationException("Invalid finalized archive item");
        var start = r.ScheduledStartTime != default ? r.ScheduledStartTime : r.ActualStartTime ?? default;
        return new TvAirRecordingHistoryDto
        {
            ReservationId = r.ReservationId, RecordingId = r.RecordingId,
            ServiceName = r.ServiceName, ProgramTitle = r.EventTitle, Genre = r.Genre, GenreCodes = r.GenreCodes,
            NetworkId = r.NetworkId, TransportStreamId = r.TransportStreamId, ServiceId = r.ServiceId,
            EventId = r.EventId, ScheduledStartTime = r.ScheduledStartTime,
            Start = start, End = r.ActualEndTime ?? start, ActualStart = r.ActualStartTime,
            ActualEnd = r.ActualEndTime, Result = r.Result, EndReason = r.EndReason,
            FileCreated = r.FileCreated, ResultFinalized = r.ResultFinalized, Succeeded = r.Succeeded,
            DropCount = r.Drop, ErrorCount = r.Error, ScrambleCount = r.Scramble,
            TargetServiceScrambleCount = r.TargetServiceScramble, QualityDataAvailable = r.QualityDataAvailable,
            QualityCompleteness = r.QualityCompleteness, QualitySource = r.QualitySource,
            Summary = item.Summary, Detail = item.Detail, ExtendedItems = item.ExtendedItems
        };
    }

    private static ArchivePage CheckArchivePage(TvAirRecordingArchivePage page, ArchiveState state)
    {
        if (string.IsNullOrEmpty(page.Generation) || string.IsNullOrEmpty(page.NextCursor)
            || page.Items is null || page.Items.Count > 100
            || (page.HasMore && page.NextCursor == state.Cursor)
            || (state.Generation is not null && page.Generation != state.Generation))
            throw new InvalidOperationException("Invalid archive continuation");
        return new ArchivePage(state.Cursor, page.NextCursor, page.Generation, page.Items.Select(ArchiveRow).ToArray());
    }

    private static IReadOnlyList<TvAirRecordingHistoryDto> SyncRecordingArchive(ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirReservationDto> origins)
    {
        lock (RecordingFactsPersistenceGate)
        {
            if (!EnsureRecordingFactsLoaded(context)) throw new InvalidOperationException("Recording facts unavailable");
            var storage = context.Storage;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var archiveStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            long? revision = null;
            T Read<T>(string key) where T : class
            {
                var read = storage.Get(ArchiveNamespace, key);
                if (!read.Succeeded || read.Value is null || read.Value.Value?.ToString() is not string json)
                    throw new InvalidOperationException("Archive checkpoint unavailable");
                if (key == ArchiveHead) revision = read.Value.Revision;
                return JsonSerializer.Deserialize<T>(json, JsonOptions)
                    ?? throw new InvalidOperationException("Invalid archive state");
            }
            void Write(string key, object value, long? expected)
            {
                var json = JsonSerializer.Serialize(value, JsonOptions);
                var write = storage.Set(ArchiveNamespace, key, json, expected);
                if (!write.Succeeded) throw new InvalidOperationException("Archive commit failed");
                var check = storage.Get(ArchiveNamespace, key);
                if (!check.Succeeded || check.Value is null || check.Value.Value?.ToString() != json)
                    throw new InvalidOperationException("Archive readback failed");
                if (key == ArchiveHead) revision = check.Value.Revision;
            }
            void Collect(string batch, int count)
            {
                for (var j = 0; j < count; j++)
                    storage.Delete(ArchiveNamespace, PageKey(batch, j), expectedRevision: null);
            }
            static string PageKey(string batch, int index)
                => batch + "-" + index.ToString(CultureInfo.InvariantCulture);
            var state = storage.Exists(ArchiveNamespace, ArchiveHead)
                ? Read<ArchiveState>(ArchiveHead) : new ArchiveState();
            if (state.Pages < 0 || (state.Ready && state.Pages == 0) || ((state.Ready || state.Pages > 0) &&
                (!Guid.TryParseExact(state.Batch, "N", out _) || state.Generation is null || state.Cursor is null)))
                throw new InvalidOperationException("Invalid archive checkpoint");
            // Reclaim unreferenced pages after a crash between writing a page and
            // switching the head, or between the final checkpoint and cleanup.
            if (state.Batch is null && revision is not null && _archiveCleanupContext != context)
            {
                foreach (var orphan in storage.ListKeys(ArchiveNamespace))
                    if (orphan != ArchiveHead) storage.Delete(ArchiveNamespace, orphan, expectedRevision: null);
                _archiveCleanupContext = context;
            }
            // Reuse only verified pages from this call. Older pages are read
            // from staging on demand, including after process restart.
            var recent = new Dictionary<int, ArchivePage>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var restarted = false;
            while (!state.Ready)
            {
                lock (Gate) if (!ReferenceEquals(context, _runtimeContext)) throw new OperationCanceledException();
                var page = context.Recordings.ReadArchive(new TvAirRecordingArchiveQuery(
                    Cursor: state.Cursor, Limit: 100, IncludeProgramDetails: true));
                if (page.ResyncRequired)
                {
                    if (restarted || state.Cursor is null) throw new InvalidOperationException("Archive resync unsuccessful");
                    restarted = true;
                    var previous = state;
                    state = new ArchiveState();
                    Write(ArchiveHead, state, revision);
                    if (previous.Batch is not null) Collect(previous.Batch, previous.Pages);
                    recent.Clear();
                    visited.Clear();
                    continue;
                }
                var staged = CheckArchivePage(page, state);
                if (page.HasMore && !visited.Add(staged.Next))
                    throw new InvalidOperationException("Repeated archive continuation");
                if (!page.HasMore && staged.Rows.Length == 0 && state.Pages == 0 && !state.Rebuild)
                {
                    if (state.Cursor != staged.Next)
                        Write(ArchiveHead, new ArchiveState(Cursor: staged.Next, Rebuild: false), revision);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"RECORDING_ARCHIVE result=UNCHANGED rows=0 elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(archiveStart).TotalMilliseconds:0}");
#endif
                    return Array.Empty<TvAirRecordingHistoryDto>();
                }
                var batch = state.Batch ?? Guid.NewGuid().ToString("N");
                Write(PageKey(batch, state.Pages), staged, null);
                recent.Remove(state.Pages - 4);
                recent[state.Pages] = staged;
                state = new ArchiveState(staged.Next, staged.Generation, batch, checked(state.Pages + 1),
                    state.Rebuild, !page.HasMore);
                Write(ArchiveHead, state, revision);
            }

            // Walk backwards: the last occurrence in the ledger wins, including
            // repeated pages, out-of-order broadcast dates and revised results.
            var latest = new Dictionary<string, TvAirRecordingHistoryDto>(StringComparer.Ordinal);
            var cursor = state.Cursor;
            for (var i = state.Pages - 1; i >= 0; i--)
            {
                var page = recent.TryGetValue(i, out var verified)
                    ? verified : Read<ArchivePage>(PageKey(state.Batch!, i));
                if (page.Next != cursor || page.Generation != state.Generation)
                    throw new InvalidOperationException("Broken archive page chain");
                cursor = page.Previous;
                for (var j = page.Rows.Length - 1; j >= 0; j--)
                    latest.TryAdd(page.Rows[j].ReservationId, page.Rows[j]);
            }
            if (state.Rebuild && cursor is not null) throw new InvalidOperationException("Incomplete archive rebuild");
            if (latest.Values.Any(row => !row.ResultFinalized || string.IsNullOrWhiteSpace(row.ReservationId)))
                throw new InvalidOperationException("Invalid staged recording");
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var archiveRead = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var applied = ApplyArchive(context, origins, latest, state.Rebuild);
            Write(ArchiveHead, new ArchiveState(Cursor: state.Cursor, Rebuild: false), revision);
            Collect(state.Batch!, state.Pages);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"RECORDING_ARCHIVE result=COMMITTED pages={state.Pages} rows={latest.Count} rebuild={state.Rebuild} readAndStageMs={System.Diagnostics.Stopwatch.GetElapsedTime(archiveStart, archiveRead).TotalMilliseconds:0} applyAndCleanupMs={System.Diagnostics.Stopwatch.GetElapsedTime(archiveRead).TotalMilliseconds:0}");
#endif
            return applied;
        }
    }

    private static TvAirRecordingHistoryDto[] ApplyArchive(ITvAirPluginRuntimeContext context, IReadOnlyList<TvAirReservationDto> origins,
        Dictionary<string, TvAirRecordingHistoryDto> latest, bool rebuild)
    {
        var cutoff = GetDataResetCutoff(context);
        if (cutoff is null && context.Storage.Exists(DataLifecycleStorageNamespace, DataResetCutoffStorageKey))
            throw new InvalidOperationException("Reset boundary unavailable");
        var rows = latest.Values.Where(row => cutoff is null || (row.ActualStart ?? row.Start) >= cutoff.Value).ToArray();
        var incoming = rows.ToDictionary(row => row.ReservationId, UsageRecordingIdentity, StringComparer.Ordinal);
        var months = new HashSet<string>(StringComparer.Ordinal);
        lock (Gate)
        {
            if (!ReferenceEquals(context, _runtimeContext) || !_recordingFactsLoaded) throw new OperationCanceledException();
            IEnumerable<string> keys = rebuild ? RecordingFacts.Keys :
                latest.Keys.Where(FactsByReservation.ContainsKey).SelectMany(key => FactsByReservation[key]);
            foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
            {
                var old = RecordingFacts[key];
                if (!old.ArchiveOwned || (!rebuild && !latest.ContainsKey(old.ReservationId))) continue;
                if (incoming.TryGetValue(old.ReservationId, out var replacement) && replacement == key) continue;
                var month = RecordingFactMonthKey(old);
                months.Add(month);
                FactMonths[month].Remove(key);
                FactsByReservation[old.ReservationId].Remove(key);
                PendingOriginChecks.Remove(key);
                RecordingFacts.Remove(key);
                _recordingFactsGeneration++;
                _admittedView = _finalizedView = _countedView = null;
                if (_usageTotalsInitialized && UsageCountedRecordingKeys.Remove(UsageRecordingLedgerKey(key)))
                {
                    _usageTotals = _usageTotals with { RecordingTotal = Math.Max(0L, _usageTotals.RecordingTotal - 1) };
                    _usageRecordingLedgerRevision++;
                    _usageTotalsDirty = true;
                }
            }
            RecordingFactsDirtyMonths.UnionWith(months);
        }
        MergeRecordingRows(context, rows, origins, archive: true);
        lock (Gate)
            if (!_recordingFactsLoaded || RecordingFactsDirtyMonths.Count != 0 || !ReferenceEquals(context, _runtimeContext))
                throw new InvalidOperationException("Archive projection pending");
        return rows;
    }
}
