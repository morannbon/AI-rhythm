namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    // Keep the first occurrence order of GroupBy, including equal-rank ties.
    // This order is also used when two observations tie at the ledger limit.
    private static List<T> BestLearningSignals<T>(IEnumerable<T> source,
        Func<T, (string Key, string Work, double Confidence, double Fitness)> describe)
    {
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var winners = new List<T>();
        foreach (var item in source)
        {
            var row = describe(item);
            if (string.IsNullOrWhiteSpace(row.Key) || string.IsNullOrWhiteSpace(row.Work)) continue;
            if (!positions.TryGetValue(row.Key, out var index))
            {
                positions.Add(row.Key, winners.Count);
                winners.Add(item);
                continue;
            }
            var prior = describe(winners[index]);
            var order = row.Confidence.CompareTo(prior.Confidence);
            if (order > 0 || (order == 0 && row.Fitness.CompareTo(prior.Fitness) > 0))
                winners[index] = item;
        }
        return winners;
    }

    // An observation below the active cutoff must survive until its next
    // independent day. It cannot contribute to the active model by itself.
    private sealed class PendingLearningRows<T> where T : class
    {
        private readonly Dictionary<string, T> previous = new(StringComparer.Ordinal);
        private readonly Func<T, string> keyOf;
        private readonly Func<T, string> dateOf;
        private readonly int limit;

        internal PendingLearningRows(int capacity, Func<T, string> key, Func<T, string> date)
        {
            limit = capacity;
            keyOf = key;
            dateOf = date;
        }

        internal void Load(T[]? rows, Dictionary<string, T> active)
        {
            if (rows is null) return;
            foreach (var row in rows)
            {
                if (row is null || previous.Count >= limit) break;
                var key = keyOf(row);
                if (!string.IsNullOrWhiteSpace(key) && !active.ContainsKey(key)) previous.TryAdd(key, row);
            }
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        internal int Resumed { get; private set; }
        internal int Promoted { get; private set; }
#endif
        internal void ObserveAgain(string key, Dictionary<string, T> active)
        {
            if (!previous.TryGetValue(key, out var row) || !active.TryAdd(key, row)) return;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            Resumed++;
#endif
        }

        internal T[] Finish(Dictionary<string, T> all, Dictionary<string, T> active, out bool changed)
        {
            if (previous.Count == 0 && ReferenceEquals(all, active))
            {
                changed = false;
                return Array.Empty<T>();
            }
            var next = new Dictionary<string, T>(previous, StringComparer.Ordinal);
            if (!ReferenceEquals(all, active))
                foreach (var item in all)
                    if (!active.ContainsKey(item.Key)) next[item.Key] = item.Value;
            foreach (var key in previous.Keys)
                if (active.ContainsKey(key))
                {
                    next.Remove(key);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    Promoted++;
#endif
                }
            if (next.Count > limit)
                next = next.Values.OrderByDescending(dateOf, StringComparer.Ordinal)
                    .ThenBy(keyOf, StringComparer.Ordinal).Take(limit).ToDictionary(keyOf, StringComparer.Ordinal);
            changed = NormalizationModelContentChanged(previous, next);
            return next.Values.ToArray();
        }
    }

    private const int BackupItemCharacters = 16 * 1024 * 1024;
    private const int MaxLearningBytes = 64 * 1024 * 1024;
    private sealed record LearningEnvelope(string Codec, string Key, int Bytes, string Digest, byte[] Payload);

    private static string PackLearning(string key, byte[] raw)
    {
        if (raw.Length == 0 || raw.Length > MaxLearningBytes) throw new InvalidDataException();
        using var output = new MemoryStream();
        using (var stream = new System.IO.Compression.BrotliStream(output,
            System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            stream.Write(raw);
        var packet = new LearningEnvelope("br1", key, raw.Length, Convert.ToHexString(SHA256.HashData(raw)), output.ToArray());
        var json = JsonSerializer.Serialize(packet, JsonOptions);
        if (json.Length > BackupItemCharacters) throw new InvalidDataException("Learning record exceeds backup capacity");
        return json;
    }

    private static T DecodeLearning<T>(string key, string json, out bool packed) where T : class
    {
        if (json.Length > MaxLearningBytes) throw new InvalidDataException();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        packed = root.TryGetProperty("codec", out _);
        if (!packed)
        {
            // Validate original documents before a lossless format-only migration.
            if (!root.TryGetProperty("observations", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid legacy learning document");
            return root.Deserialize<T>(JsonOptions) ?? throw new InvalidDataException();
        }
        var raw = UnpackLearning(key, root);
        return JsonSerializer.Deserialize<T>(raw, JsonOptions) ?? throw new InvalidDataException();
    }

    private static byte[] UnpackLearning(string key, JsonElement root)
    {
        var packet = root.Deserialize<LearningEnvelope>(JsonOptions) ?? throw new InvalidDataException();
        if (packet.Codec != "br1" || packet.Key != key || packet.Bytes <= 0 || packet.Bytes > MaxLearningBytes
            || packet.Payload is null || packet.Payload.Length == 0) throw new InvalidDataException();
        var raw = new byte[packet.Bytes];
        using var decoder = new System.IO.Compression.BrotliDecoder();
        var status = decoder.Decompress(packet.Payload, raw, out var consumed, out var written);
        if (status != System.Buffers.OperationStatus.Done || consumed != packet.Payload.Length || written != raw.Length
            || !string.Equals(Convert.ToHexString(SHA256.HashData(raw)), packet.Digest, StringComparison.Ordinal))
            throw new InvalidDataException("Damaged learning document");
        return raw;
    }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
    private readonly struct LearningStorageRead
    {
        private readonly long start;
        private readonly long bytes;

        public LearningStorageRead()
        {
            start = System.Diagnostics.Stopwatch.GetTimestamp();
            bytes = GC.GetAllocatedBytesForCurrentThread();
        }

        internal void Complete(string key, bool success)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            WriteDeveloperLog($"LEARNING_STORAGE_GET key={key} succeeded={success} elapsedMs={elapsed.TotalMilliseconds:0.0} allocatedBytes={allocated} scope=host_call_current_thread");
        }
    }
#endif

    private sealed record LegacyLearning<T>(string Json, T State) where T : class;

    private static void ValidateLearningState<T>(T document) where T : class
    {
        var valid = document switch
        {
            NormalizationLearnerMemoryState state => state.SchemaVersion == NormalizationLearnerMemorySchemaVersion && state.Observations is not null,
            NormalizationLearnerLongTermState state => (state.SchemaVersion == 1 || state.SchemaVersion == NormalizationLearnerLongTermSchemaVersion) && state.Observations is not null,
            NormalizationLearnerHypothesisState state => state.SchemaVersion == NormalizationLearnerHypothesisSchemaVersion && state.Observations is not null,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Unsupported learning schema");
    }

    private static void CheckLearningBackup(string key, string json)
    {
        switch (key)
        {
            case NormalizationLearnerStorageKey:
                ValidateLearningState(DecodeLearning<NormalizationLearnerMemoryState>(key, json, out _)); break;
            case NormalizationLearnerLongTermStorageKey:
                ValidateLearningState(DecodeLearning<NormalizationLearnerLongTermState>(key, json, out _)); break;
            case NormalizationLearnerHypothesisStorageKey:
                ValidateLearningState(DecodeLearning<NormalizationLearnerHypothesisState>(key, json, out _)); break;
        }
    }

    // Read Host Storage on every pass. Keep one decoded generation per runtime
    // and state type, without retaining a second copy of a large JSON string.
    private sealed class LearningDocument<T> where T : class
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ITvAirPluginRuntimeContext, LearningDocument<T>> Documents = new();
        private byte[]? fingerprint;
        private bool compressed;
        private T? value;
        private static byte[] Fingerprint(string json)
            => SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(json.AsSpan()));

        private static readonly ConditionalLearning<T> Conditional = new();
        internal static void Clear()
        {
            Conditional.Clear();
            Documents.Clear();
        }

        internal static bool Save(ITvAirPluginRuntimeContext context, string key, T state, long? revision, string? original = null)
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            ValidateLearningState(state);
            var raw = original is null ? JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions)
                : new UTF8Encoding(false, true).GetBytes(original);
            var json = PackLearning(key, raw);
            if (original is not null)
            {
                if (!revision.HasValue) throw new InvalidDataException("Missing migration revision");
                using var check = JsonDocument.Parse(json);
                if (!raw.AsSpan().SequenceEqual(UnpackLearning(key, check.RootElement)))
                    throw new InvalidDataException("Learning migration round trip failed");
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var encoded = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var written = context.Storage.Set(NormalizationLearnerStorageNamespace, key, json, expectedRevision: revision);
            var verified = written.Succeeded && string.Equals(written.Value?.Value?.ToString(), json, StringComparison.Ordinal);
            if (verified)
            {
                Conditional.Clear();
                var entry = Documents.GetValue(context, static _ => new LearningDocument<T>());
                lock (entry)
                {
                    entry.fingerprint = Fingerprint(json);
                    entry.value = state;
                    entry.compressed = true;
                }
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"LEARNING_SAVE key={key} migration={original is not null} rawBytes={raw.Length} chars={json.Length} encodeMs={System.Diagnostics.Stopwatch.GetElapsedTime(started, encoded).TotalMilliseconds:0} commitMs={System.Diagnostics.Stopwatch.GetElapsedTime(encoded).TotalMilliseconds:0} succeeded={written.Succeeded} verified={verified}");
#endif
            return verified;
        }

        internal static void Migrate(ITvAirPluginRuntimeContext context, string key,
            LegacyLearning<T> source, long? revision)
        {
            try
            {
                // Never reconstruct an unchanged legacy document from model fields.
                // Preserve unknown fields, ordering, dates and all numeric representations.
                if (!Save(context, key, source.State, revision, source.Json))
                    throw new IOException("Migration was not confirmed");
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            {
                WriteDeveloperLog($"LEARNING_MIGRATION key={key} result=UNCONFIRMED type={ex.GetType().Name}");
            }
#else
            catch (Exception) { /* Continue with the validated state. Recheck storage on the next read. */ }
#endif
        }

        internal static T? Read(ITvAirPluginRuntimeContext context, string key, out long? revision, out LegacyLearning<T>? legacy)
        {
            LegacyLearning<T>? original = null;
            T Restore(global::TvAIrPlugin.Storage.PluginStorageEntry item)
            {
                var json = item.Value?.ToString();
                if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("Unreadable learning document");
                var decoded = RestoreVerified(context, key, json, out var packed);
                if (!packed) original = new LegacyLearning<T>(json, decoded);
                return decoded;
            }

            try
            {
                var value = Conditional.Read(context, NormalizationLearnerStorageNamespace, key,
                    () => context.Storage.Get(NormalizationLearnerStorageNamespace, key),
                    Restore, _ => original is null, out revision);
                if (value is null) Documents.Remove(context);
                legacy = original;
                return value;
            }
            catch
            {
                Documents.Remove(context);
                throw;
            }
        }

        private static T RestoreVerified(ITvAirPluginRuntimeContext context, string key, string json, out bool packed)
        {
            var hash = Fingerprint(json);
            var entry = Documents.GetValue(context, static _ => new LearningDocument<T>());
            T decoded;
            bool hit;
            lock (entry)
            {
                hit = entry.value is not null && entry.fingerprint is not null && hash.AsSpan().SequenceEqual(entry.fingerprint);
                if (hit) decoded = entry.value!;
                else
                {
                    decoded = DecodeLearning<T>(key, json, out var isCompressed);
                    ValidateLearningState(decoded);
                    entry.fingerprint = hash;
                    entry.value = decoded;
                    entry.compressed = isCompressed;
                }
                packed = entry.compressed;
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            var format = packed ? "br1" : "legacy";
            WriteDeveloperLog($"LEARNING_READ key={key} chars={json.Length} reused={hit} format={format}");
#endif
            return decoded;
        }
    }

    // A separate additive feature ledger: one vote per independent quoted Work,
    // across sessions and days. Never store an inferred answer or a shortened
    // programme title as its own evidence. Conflicted families count as neither
    // positive nor negative. The original multi-day title-memory schema stays intact.
    private const string QuotedDescriptionRoleEvidenceStorageKey = "quoted_description_role_families_v1";
    private const int QuotedDescriptionRoleEvidenceLimit = 16384;
    private static readonly object QuotedDescriptionRoleEvidenceGate = new();
    private sealed record QuotedDescriptionRoleFamily(string WorkHash, bool Descriptive, bool Continuation);
    private sealed record QuotedDescriptionRoleFamilyState(int SchemaVersion, QuotedDescriptionRoleFamily[] Families);

    internal static (int Descriptive, int Continuation) ObserveQuotedDescriptionRoleFamilies(
        IReadOnlyCollection<string> descriptiveWorks, IReadOnlyCollection<string> continuationWorks)
    {
        static (int Descriptive, int Continuation) Count(
            IEnumerable<(bool Descriptive, bool Continuation)> values)
        {
            var descriptive = 0;
            var continuation = 0;
            foreach (var value in values)
            {
                if (value.Descriptive == value.Continuation)
                    continue;
                if (value.Descriptive) descriptive++;
                else continuation++;
            }
            return (descriptive, continuation);
        }

        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;

        // Store hashes of independently identified Works, never a dictionary of
        // programme titles, promotional copy or raw EPG strings.
        static string FamilyId(string work) => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(work))).ToLowerInvariant();

        var current = new Dictionary<string, (bool Descriptive, bool Continuation)>(StringComparer.Ordinal);
        foreach (var work in descriptiveWorks)
            current[FamilyId(work)] = (true, false);
        foreach (var work in continuationWorks)
        {
            var key = FamilyId(work);
            current.TryGetValue(key, out var entry);
            current[key] = (entry.Descriptive, true);
        }
        if (context is null)
            return Count(current.Values);

        lock (QuotedDescriptionRoleEvidenceGate)
        {
            var stored = new Dictionary<string, (bool Descriptive, bool Continuation)>(StringComparer.Ordinal);
            try
            {
                var read = context.Storage.Get(NormalizationLearnerStorageNamespace,
                    QuotedDescriptionRoleEvidenceStorageKey);
                var json = read.Succeeded ? read.Value?.Value?.ToString() : null;
                // Read errors, corrupt data, or a future incompatible schema are
                // never grounds for replacing a user's accumulated evidence.
                if ((!read.Succeeded && read.Error?.Code != TvAirErrorCode.EntityNotFound)
                    || (read.Succeeded && string.IsNullOrWhiteSpace(json)))
                    return Count(current.Values);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var state = JsonSerializer.Deserialize<QuotedDescriptionRoleFamilyState>(json, JsonOptions);
                    if (state is null || state.SchemaVersion != 1 || state.Families is null)
                        return Count(current.Values);
                    foreach (var x in state.Families)
                    {
                        if (x.WorkHash.Length != 64 || !x.WorkHash.All(Uri.IsHexDigit))
                            return Count(current.Values);
                        stored[x.WorkHash] = (x.Descriptive, x.Continuation);
                    }
                }
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                // Invalid storage is not evidence that the old learner may be replaced.
                // Keep the in-memory current evidence, with no destructive write.
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"QUOTED_DESCRIPTION_ROLE_MEMORY result=READ_FAILED type={ex.GetType().Name} action=current_only_no_overwrite");
                #endif
                return Count(current.Values);
            }

            var changed = false;
            foreach (var entry in current)
            {
                if (!stored.TryGetValue(entry.Key, out var previous))
                {
                    if (stored.Count >= QuotedDescriptionRoleEvidenceLimit)
                        continue;
                    stored[entry.Key] = entry.Value;
                    changed = true;
                    continue;
                }
                var combined = (previous.Descriptive || entry.Value.Descriptive,
                    previous.Continuation || entry.Value.Continuation);
                if (combined != previous)
                {
                    stored[entry.Key] = combined;
                    changed = true;
                }
            }
            if (changed)
            {
                try
                {
                    var state = new QuotedDescriptionRoleFamilyState(1, stored
                        .OrderBy(x => x.Key, StringComparer.Ordinal)
                        .Select(x => new QuotedDescriptionRoleFamily(x.Key, x.Value.Descriptive, x.Value.Continuation))
                        .ToArray());
                    var result = context.Storage.Set(NormalizationLearnerStorageNamespace,
                        QuotedDescriptionRoleEvidenceStorageKey, JsonSerializer.Serialize(state, JsonOptions), expectedRevision: null);
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    if (!result.Succeeded)
                        WriteDeveloperLog("QUOTED_DESCRIPTION_ROLE_MEMORY result=WRITE_FAILED action=retain_in_memory_learning");
                    #endif
                }
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                catch (Exception ex)
                #else
                catch (Exception)
                #endif
                {
                    #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    WriteDeveloperLog($"QUOTED_DESCRIPTION_ROLE_MEMORY result=WRITE_ERROR type={ex.GetType().Name} action=retain_in_memory_learning");
                    #endif
                }
            }
            return Count(stored.Values);
        }

    }

    // Read existing cross-day title observations for the independent right-hand
    // description-role learner. The original observations remain authoritative;
    // this read neither mutates storage nor converts a hypothesis into a fact.
    internal static IReadOnlyList<string> GetNormalizationLearnerObservedTitles()
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return Array.Empty<string>();
        try
        {
            var state = LearningDocument<NormalizationLearnerMemoryState>.Read(context, NormalizationLearnerStorageKey, out _, out _);
            if (state?.SchemaVersion != NormalizationLearnerMemorySchemaVersion)
                return Array.Empty<string>();
            return ProjectPersistedNormalizationTitles(state);
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"QUOTED_DESCRIPTION_ROLE_MEMORY result=READ_FAILED type={ex.GetType().Name} action=current_epg_only");
            #endif
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> ProjectPersistedNormalizationTitles(NormalizationLearnerMemoryState state)
        => (state.Observations ?? Array.Empty<NormalizationLearnerMemoryObservation>())
            .Where(x => x.DistinctObservationDays > 0 && !string.IsNullOrWhiteSpace(x.ComparableTitle))
            .Select(x => x.ComparableTitle)
            .Distinct(StringComparer.Ordinal)
            .Take(NormalizationLearnerMemoryLimit)
            .ToArray();

    internal static Dictionary<string, int> ObserveNormalizationLearnerTitles(DateOnly observationDate, IEnumerable<string> currentComparableTitles,
        out IReadOnlyList<string>? persistedTitles)
    {
        persistedTitles = null;
        NormalizationLearnerMemoryState? persistedState = null;
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;

        var todayText = observationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var observations = new Dictionary<string, NormalizationLearnerMemoryObservation>(StringComparer.Ordinal);
        var pending = new PendingLearningRows<NormalizationLearnerMemoryObservation>(NormalizationLearnerMemoryLimit, static x => x.ComparableTitle, static x => x.LastObservedDate);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loaded = 0;
#endif
        var readFailed = false;
        LegacyLearning<NormalizationLearnerMemoryState>? legacy = null;
        long? priorRevision = null;
        var schemaMismatch = false;

        if (context is not null)
        {
            try
            {
                var state = LearningDocument<NormalizationLearnerMemoryState>.Read(context, NormalizationLearnerStorageKey, out priorRevision, out legacy);
                if (state is not null)
                {
                    foreach (var item in state.Observations ?? Array.Empty<NormalizationLearnerMemoryObservation>())
                    {
                        if (string.IsNullOrWhiteSpace(item.ComparableTitle) || item.DistinctObservationDays <= 0)
                            continue;
                        observations[item.ComparableTitle] = item;
                    }
                    pending.Load(state.Pending, observations);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    loaded = observations.Count;
#endif
                    persistedState = state;
                }
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                readFailed = true;
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_MEMORY result=LOAD_ERROR type={ex.GetType().Name} action=skip_write");
                #endif
            }
        }

        // 処理条件 — The cap can drop every tentative new item. Retain the prior canonical content so a no-op
        // truncation is not mistaken for a new learning day.
        var originalAtCapacity = observations.Count >= NormalizationLearnerMemoryLimit
            ? new Dictionary<string, NormalizationLearnerMemoryObservation>(observations, StringComparer.Ordinal)
            : null;
        var changed = false;
        foreach (var title in currentComparableTitles.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
        {
            pending.ObserveAgain(title, observations);
            if (observations.TryGetValue(title, out var existing))
            {
                if (string.CompareOrdinal(todayText, existing.LastObservedDate) > 0)
                {
                    observations[title] = existing with
                    {
                        LastObservedDate = todayText,
                        DistinctObservationDays = Math.Max(1, existing.DistinctObservationDays) + 1
                    };
                    changed = true;
                }
            }
            else
            {
                observations[title] = new NormalizationLearnerMemoryObservation(title, todayText, todayText, 1);
                changed = true;
            }
        }

        var considered = observations;
        if (observations.Count > NormalizationLearnerMemoryLimit)
        {
            observations = observations.Values
                .OrderByDescending(x => x.DistinctObservationDays)
                .ThenByDescending(x => x.LastObservedDate, StringComparer.Ordinal)
                .ThenBy(x => x.ComparableTitle, StringComparer.Ordinal)
                .Take(NormalizationLearnerMemoryLimit)
                .ToDictionary(x => x.ComparableTitle, StringComparer.Ordinal);
            changed = true;
        }

        if (changed && originalAtCapacity is not null
            && !NormalizationModelContentChanged(originalAtCapacity, observations))
            changed = false;

        var pendingRows = pending.Finish(considered, observations, out var pendingChanged);
        changed |= pendingChanged;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"LEARNING_CAPACITY key={NormalizationLearnerStorageKey} active={observations.Count} pending={pendingRows.Length} pendingChanged={pendingChanged} day={todayText} resumed={pending.Resumed} promoted={pending.Promoted}");
#endif
        if (context is not null && !readFailed && !changed && !schemaMismatch && legacy is not null)
            LearningDocument<NormalizationLearnerMemoryState>.Migrate(context, NormalizationLearnerStorageKey, legacy, priorRevision);
        if (context is not null && !readFailed && (changed || schemaMismatch))
        {
            // Do not pass tentative observations to other consumers on a failed commit.
            persistedState = null;
            try
            {
                var state = new NormalizationLearnerMemoryState(
                    NormalizationLearnerMemorySchemaVersion,
                    "normalization_learner_v4_role_validation_temporal_memory",
                    DateTimeOffset.Now,
                    observations.Values
                        .OrderBy(x => x.ComparableTitle, StringComparer.Ordinal)
                        .ToArray(), pendingRows);
                var verified = LearningDocument<NormalizationLearnerMemoryState>.Save(context, NormalizationLearnerStorageKey, state, priorRevision);
                if (verified) persistedState = state;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (!verified)
                    WriteDeveloperLog($"NORMALIZATION_LEARNER_MEMORY result=WRITE_UNVERIFIED loaded={loaded} stored={observations.Count} schemaMismatch={schemaMismatch}");
#endif
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_MEMORY result=WRITE_ERROR type={ex.GetType().Name} loaded={loaded} current={observations.Count} productionMutation=False");
                #endif
            }
        }

        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var maxDays = observations.Count == 0 ? 0 : observations.Values.Max(x => x.DistinctObservationDays);
        var multiDay = observations.Values.Count(x => x.DistinctObservationDays >= 2);
        WriteDeveloperLog($"NORMALIZATION_LEARNER_MEMORY result=OK loaded={loaded} stored={observations.Count} multiDayTitles={multiDay} maxObservationDays={maxDays} changed={changed} schema={NormalizationLearnerMemorySchemaVersion} logic=normalization_learner_v4_role_validation_temporal_memory storage=plugin_storage shadowOnly=False promotionConsumer=True productionMutation=strict_promotion_only scoreMutation=via_canonical_identity evidenceMutation=via_canonical_identity");
        #endif

        // Reuse only the loaded or confirmed committed state during this render; otherwise the
        // identity consumer reads the store normally. Never reuse across reset, restore or render.
        if (persistedState is not null)
            persistedTitles = ProjectPersistedNormalizationTitles(persistedState);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"NORMALIZATION_TITLE_MEMORY_REUSE result={(persistedTitles is null ? "FALLBACK" : "VERIFIED")} scope=single_render count={persistedTitles?.Count ?? 0}");
#endif
        return observations.ToDictionary(x => x.Key, x => Math.Max(1, x.Value.DistinctObservationDays), StringComparer.Ordinal);
    }

    internal static void PersistNormalizationLearnerExternalStructuralEvidence(IEnumerable<AIrhythmExternalEvidence> incoming)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return;

        var items = incoming
            .Where(x => x is not null
                && string.Equals(x.ProviderId, AIrhythmExternalLookupAdapter.TvMazeProviderId, StringComparison.OrdinalIgnoreCase)
                && x.Verdict == AIrhythmExternalEvidenceVerdict.Supported
                && (x.VerdictReason is AIrhythmExternalEvidenceVerdictReason.CanonicalTitleMatch or AIrhythmExternalEvidenceVerdictReason.AliasMatch)
                && (x.MediaType is "tv" or "alias")
                && (x.MediaType != "alias" || string.Equals(x.ParentShowId, x.EntityId, StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(x.CanonicalTitle))
            .ToArray();
        if (items.Length == 0)
            return;

        var observations = new Dictionary<string, NormalizationLearnerExternalStructuralObservation>(StringComparer.OrdinalIgnoreCase);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loaded = 0;
#endif
        var changed = false;
        try
        {
            var stored = context.Storage.Get(NormalizationLearnerStorageNamespace, NormalizationLearnerExternalStructuralStorageKey);
            var json = stored.Succeeded ? stored.Value?.Value?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                var state = JsonSerializer.Deserialize<NormalizationLearnerExternalStructuralState>(json, JsonOptions);
                if (state is not null && state.SchemaVersion == NormalizationLearnerExternalStructuralSchemaVersion)
                {
                    foreach (var item in state.Observations ?? Array.Empty<NormalizationLearnerExternalStructuralObservation>())
                    {
                        if (!string.Equals(item.ProviderId, AIrhythmExternalLookupAdapter.TvMazeProviderId, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(item.Verdict, AIrhythmExternalEvidenceVerdict.Supported.ToString(), StringComparison.Ordinal)
                            || string.IsNullOrWhiteSpace(item.EntityId))
                        {
                            changed = true;
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(item.EvidenceKey))
                            observations[item.EvidenceKey] = item;
                    }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    loaded = observations.Count;
#endif
                }
            }
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_MEMORY result=LOAD_ERROR type={ex.GetType().Name} action=preserve_runtime_only networkRequestsAdded=False");
            #endif
        }

        foreach (var item in items)
        {
            // Validate and normalize the provider identity once before using it as a persistent key.
            var entityId = (item.EntityId ?? string.Empty).Trim();
            if (entityId.Length == 0)
                continue;

            var canonical = (item.CanonicalTitle ?? string.Empty).Trim();
            var aliases = (item.Aliases ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToArray();
            var canonicalKey = AIrhythmRecommendationEngine.ExternalPreEvaluationTitleKey(canonical);
            if (canonicalKey.Length == 0)
                continue;

            // 外部情報 — A verified show ID is the single key for all aliases of the same work.
            // Episode names are never stored as independent work-identity evidence.
            var evidenceKey = $"{item.ProviderId}|{entityId}";
            if (observations.TryGetValue(evidenceKey, out var existing))
            {
                var mergedAliases = (existing.Aliases ?? Array.Empty<string>())
                    .Concat(aliases)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(64)
                    .ToArray();
                var updated = existing with
                {
                    EntityId = entityId,
                    CanonicalTitle = canonical.Length > 0 ? canonical : existing.CanonicalTitle,
                    Aliases = mergedAliases,
                    MediaType = "tv",
                    Confidence = Math.Max(existing.Confidence, item.Confidence),
                    Verdict = item.Verdict.ToString(),
                    VerdictReason = item.VerdictReason.ToString(),
                    LastAcquiredAt = item.AcquiredAt > existing.LastAcquiredAt ? item.AcquiredAt : existing.LastAcquiredAt
                };
                if (!Equals(updated, existing))
                {
                    observations[evidenceKey] = updated;
                    changed = true;
                }
            }
            else
            {
                observations[evidenceKey] = new NormalizationLearnerExternalStructuralObservation(
                    evidenceKey, item.ProviderId ?? string.Empty, entityId, canonical, aliases,
                    "tv", null, null, Math.Clamp(item.Confidence, 0.0d, 1.0d),
                    item.Verdict.ToString(), item.VerdictReason.ToString(), item.AcquiredAt, item.AcquiredAt);
                changed = true;
            }
        }

        if (observations.Count > NormalizationLearnerExternalStructuralLimit)
        {
            observations = observations.Values
                .OrderByDescending(x => x.LastAcquiredAt)
                .ThenByDescending(x => x.Confidence)
                .Take(NormalizationLearnerExternalStructuralLimit)
                .ToDictionary(x => x.EvidenceKey, StringComparer.OrdinalIgnoreCase);
            changed = true;
        }

        if (changed)
        {
            try
            {
                var state = new NormalizationLearnerExternalStructuralState(
                    NormalizationLearnerExternalStructuralSchemaVersion,
                    "normalization_learner_v12_verified_work_identity",
                    DateTimeOffset.Now,
                    observations.Values.OrderBy(x => x.EvidenceKey, StringComparer.OrdinalIgnoreCase).ToArray());
                var json = JsonSerializer.Serialize(state, JsonOptions);
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                var written = context.Storage.Set(NormalizationLearnerStorageNamespace, NormalizationLearnerExternalStructuralStorageKey, json, expectedRevision: null);
                if (!written.Succeeded)
                    WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_MEMORY result=WRITE_FAILED loaded={loaded} stored={observations.Count} networkRequestsAdded=False");
                #else
                _ = context.Storage.Set(NormalizationLearnerStorageNamespace, NormalizationLearnerExternalStructuralStorageKey, json, expectedRevision: null);
                #endif
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_MEMORY result=WRITE_ERROR type={ex.GetType().Name} loaded={loaded} stored={observations.Count} networkRequestsAdded=False");
                #endif
            }
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var supported = observations.Values.Count(x => string.Equals(x.Verdict, AIrhythmExternalEvidenceVerdict.Supported.ToString(), StringComparison.Ordinal));
        var conflicting = observations.Values.Count(x => string.Equals(x.Verdict, AIrhythmExternalEvidenceVerdict.Conflicting.ToString(), StringComparison.Ordinal));
        var unresolved = observations.Count - supported - conflicting;
        var providers = observations.Values.Select(x => x.ProviderId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_MEMORY result=OK loaded={loaded} stored={observations.Count} providers={providers} supported={supported} conflicting={conflicting} unresolved={unresolved} changed={changed} source=authorized_lookup_results persistence=plugin_storage networkRequestsAdded=False scoreMutation=False canonicalMutation=False decisionMutation=False");
        #endif
    }

    internal static Dictionary<string, NormalizationLearnerExternalStructuralSnapshot> GetNormalizationLearnerExternalStructuralSupport(
        IEnumerable<(string HypothesisKey, string LearnedWork)> hypotheses)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        var result = new Dictionary<string, NormalizationLearnerExternalStructuralSnapshot>(StringComparer.Ordinal);
        if (context is null)
            return result;

        NormalizationLearnerExternalStructuralObservation[] observations;
        try
        {
            var stored = context.Storage.Get(NormalizationLearnerStorageNamespace, NormalizationLearnerExternalStructuralStorageKey);
            var json = stored.Succeeded ? stored.Value?.Value?.ToString() : null;
            if (string.IsNullOrWhiteSpace(json))
                return result;
            var state = JsonSerializer.Deserialize<NormalizationLearnerExternalStructuralState>(json, JsonOptions);
            if (state is null || state.SchemaVersion != NormalizationLearnerExternalStructuralSchemaVersion)
                return result;
            observations = (state.Observations ?? Array.Empty<NormalizationLearnerExternalStructuralObservation>())
                .Where(x => string.Equals(x.ProviderId, AIrhythmExternalLookupAdapter.TvMazeProviderId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Verdict, AIrhythmExternalEvidenceVerdict.Supported.ToString(), StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(x.EntityId)
                    && !string.IsNullOrWhiteSpace(x.CanonicalTitle))
                .ToArray();
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_SUPPORT result=LOAD_ERROR type={ex.GetType().Name} networkRequestsAdded=False");
            #endif
            return result;
        }

        var providerReliability = observations
            .Where(x => !string.IsNullOrWhiteSpace(x.ProviderId))
            .GroupBy(x => x.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g =>
            {
                var supported = g.Count(x => string.Equals(x.Verdict, AIrhythmExternalEvidenceVerdict.Supported.ToString(), StringComparison.Ordinal));
                var conflicting = g.Count(x => string.Equals(x.Verdict, AIrhythmExternalEvidenceVerdict.Conflicting.ToString(), StringComparison.Ordinal));
                return (supported + 2.0d) / (supported + conflicting + 4.0d);
            }, StringComparer.OrdinalIgnoreCase);

        var indexed = observations
            .Select(x => new
            {
                Observation = x,
                Keys = new[] { AIrhythmRecommendationEngine.ExternalPreEvaluationTitleKey(x.CanonicalTitle) }
                    .Concat((x.Aliases ?? Array.Empty<string>()).Select(AIrhythmRecommendationEngine.ExternalPreEvaluationTitleKey))
                    .Where(k => k.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToHashSet(StringComparer.Ordinal)
            })
            .SelectMany(row => row.Keys.Select(key => (Key: key, Row: row)))
            .ToLookup(pair => pair.Key, pair => pair.Row, StringComparer.Ordinal);

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var matchedHypotheses = 0;
#endif
        foreach (var hypothesis in hypotheses
            .Where(x => !string.IsNullOrWhiteSpace(x.HypothesisKey) && !string.IsNullOrWhiteSpace(x.LearnedWork))
            .GroupBy(x => x.HypothesisKey, StringComparer.Ordinal)
            .Select(g => g.First()))
        {
            var workKey = AIrhythmRecommendationEngine.ExternalPreEvaluationTitleKey(hypothesis.LearnedWork);
            if (workKey.Length == 0)
                continue;

            if (!indexed.Contains(workKey))
                continue;
            var matched = indexed[workKey]
                .GroupBy(x => $"{x.Observation.ProviderId}|{x.Observation.EntityId}|{AIrhythmRecommendationEngine.ExternalPreEvaluationTitleKey(x.Observation.CanonicalTitle)}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Observation.Confidence).First().Observation)
                .ToArray();
            if (matched.Length == 0)
                continue;

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            matchedHypotheses++;
#endif
            var providers = matched.Select(x => x.ProviderId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var reliability = providers.Length == 0 ? 0.5d : providers.Average(x => providerReliability.TryGetValue(x, out var value) ? value : 0.5d);
            var residual = 1.0d;
            foreach (var item in matched)
            {
                var providerWeight = providerReliability.TryGetValue(item.ProviderId, out var value) ? value : 0.5d;
                var itemSupport = Math.Clamp(item.Confidence * (0.50d + 0.50d * providerWeight), 0.0d, 0.95d);
                residual *= 1.0d - itemSupport;
            }
            var support = Math.Clamp(1.0d - residual, 0.0d, 1.0d);
            var stage = providers.Length >= 2 ? "corroborated" : "single_provider";
            result[hypothesis.HypothesisKey] = new NormalizationLearnerExternalStructuralSnapshot(
                hypothesis.HypothesisKey, support, reliability, providers.Length, matched.Length, stage);
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var providerSummary = string.Join(",", providerReliability.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}:{x.Value:0.000}"));
        WriteDeveloperLog($"NORMALIZATION_LEARNER_EXTERNAL_STRUCTURAL_SUPPORT result=OBSERVED persistedEvidence={observations.Length} matchedHypotheses={matchedHypotheses} providers=[{providerSummary}] matching=canonical_or_alias_exact_normalized providerReliability=learned_supported_vs_conflicting_beta_prior networkRequestsAdded=False decisionMutation=False canonicalMutation=False scoreMutation=False");
        #endif
        return result;
    }

    internal static Dictionary<string, NormalizationLearnerLongTermSnapshot> ObserveNormalizationLearnerLongTermFeatures(
        DateOnly observationDate,
        IEnumerable<NormalizationLearnerLongTermSignal> currentSignals)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;

        var todayText = observationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var observations = new Dictionary<string, NormalizationLearnerLongTermObservation>(StringComparer.Ordinal);
        var pending = new PendingLearningRows<NormalizationLearnerLongTermObservation>(NormalizationLearnerLongTermLimit, static x => x.HypothesisKey, static x => x.LastObservedDate);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loaded = 0;
#endif
        var readFailed = false;
        LegacyLearning<NormalizationLearnerLongTermState>? legacy = null;
        long? priorRevision = null;
        var schemaMismatch = false;

        if (context is not null)
        {
            try
            {
                var state = LearningDocument<NormalizationLearnerLongTermState>.Read(context, NormalizationLearnerLongTermStorageKey, out priorRevision, out legacy);
                if (state is not null)
                {
                    // 保存・読込 — The earlier work evidence was not identity-verified. Keep local
                    // days/confidence/role/quality and reset only contaminated external aggregates.
                    var needsExternalRevalidation = state.SchemaVersion != NormalizationLearnerLongTermSchemaVersion;
                    foreach (var item in state.Observations ?? Array.Empty<NormalizationLearnerLongTermObservation>())
                    {
                        if (string.IsNullOrWhiteSpace(item.HypothesisKey) || item.DistinctObservationDays <= 0)
                            continue;
                        observations[item.HypothesisKey] = needsExternalRevalidation
                            ? item with
                            {
                                MeanExternalStructuralSupport = 0d,
                                MeanExternalProviderReliability = 0d,
                                LastExternalProviderCount = 0,
                                LastExternalEvidenceCount = 0
                            }
                            : item;
                    }
                    if (!needsExternalRevalidation) pending.Load(state.Pending, observations);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    loaded = observations.Count;
#endif
                    schemaMismatch = needsExternalRevalidation;
                }
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                readFailed = true;
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_LONGTERM_MEMORY result=LOAD_ERROR type={ex.GetType().Name} action=skip_write");
                #endif
            }
        }

        // 処理条件 — The cap can drop every tentative new item. Retain the prior canonical content so a no-op
        // truncation is not mistaken for a new learning day.
        var originalAtCapacity = observations.Count >= NormalizationLearnerLongTermLimit
            ? new Dictionary<string, NormalizationLearnerLongTermObservation>(observations, StringComparer.Ordinal)
            : null;
        var changed = false;
        foreach (var signal in BestLearningSignals(currentSignals,
            static x => (x.HypothesisKey, x.LearnedWork, x.Confidence, x.RoleFitness)))
        {
            pending.ObserveAgain(signal.HypothesisKey, observations);
            if (observations.TryGetValue(signal.HypothesisKey, out var existing))
            {
                if (string.CompareOrdinal(todayText, existing.LastObservedDate) > 0)
                {
                    var n0 = Math.Max(1, existing.DistinctObservationDays);
                    var n1 = n0 + 1;
                    static (double Mean, double M2) UpdateMeanM2(double mean, double m2, int oldCount, double value)
                    {
                        var delta = value - mean;
                        var nextMean = mean + delta / (oldCount + 1.0d);
                        var delta2 = value - nextMean;
                        return (nextMean, m2 + delta * delta2);
                    }

                    var confidence = UpdateMeanM2(existing.MeanConfidence, existing.M2Confidence, n0, signal.Confidence);
                    var role = UpdateMeanM2(existing.MeanRoleFitness, existing.M2RoleFitness, n0, signal.RoleFitness);
                    var quality = UpdateMeanM2(existing.MeanPopulationQuality, existing.M2PopulationQuality, n0, signal.PopulationQuality);
                    observations[signal.HypothesisKey] = existing with
                    {
                        LastObservedDate = todayText,
                        DistinctObservationDays = n1,
                        MeanConfidence = confidence.Mean,
                        M2Confidence = confidence.M2,
                        MeanRoleFitness = role.Mean,
                        M2RoleFitness = role.M2,
                        MeanPopulationQuality = quality.Mean,
                        M2PopulationQuality = quality.M2,
                        MeanCollisionRate = existing.MeanCollisionRate + (signal.CollisionRate - existing.MeanCollisionRate) / n1,
                        MeanBoundaryIntrusion = existing.MeanBoundaryIntrusion + (signal.BoundaryIntrusionScore - existing.MeanBoundaryIntrusion) / n1,
                        MeanExternalStructuralSupport = existing.MeanExternalStructuralSupport + (signal.ExternalStructuralSupport - existing.MeanExternalStructuralSupport) / n1,
                        MeanExternalProviderReliability = existing.MeanExternalProviderReliability + (signal.ExternalProviderReliability - existing.MeanExternalProviderReliability) / n1,
                        LastExternalProviderCount = signal.ExternalProviderCount,
                        LastExternalEvidenceCount = signal.ExternalEvidenceCount,
                        RelationChangeDays = existing.RelationChangeDays + (string.Equals(existing.LastRelation, signal.RelationToCurrent, StringComparison.Ordinal) ? 0 : 1),
                        QualityIssueChangeDays = existing.QualityIssueChangeDays + (string.Equals(existing.LastQualityIssue, signal.QualityIssue, StringComparison.Ordinal) ? 0 : 1),
                        LastRelation = signal.RelationToCurrent,
                        LastQualityIssue = signal.QualityIssue
                    };
                    changed = true;
                }
                // 保存・読込 — Same-day rerenders deliberately never update long-term aggregates. The persistent model
                // represents independent day-level evidence, not UI refresh count or render frequency.
            }
            else
            {
                observations[signal.HypothesisKey] = new NormalizationLearnerLongTermObservation(
                    signal.HypothesisKey, signal.Kind, signal.LearnedWork, todayText, todayText, 1,
                    signal.Confidence, 0.0d, signal.RoleFitness, 0.0d, signal.PopulationQuality, 0.0d,
                    signal.CollisionRate, signal.BoundaryIntrusionScore, signal.ExternalStructuralSupport, signal.ExternalProviderReliability,
                    signal.ExternalProviderCount, signal.ExternalEvidenceCount, 0, 0, signal.RelationToCurrent, signal.QualityIssue);
                changed = true;
            }
        }

        var considered = observations;
        if (observations.Count > NormalizationLearnerLongTermLimit)
        {
            observations = observations.Values
                .OrderByDescending(x => x.DistinctObservationDays)
                .ThenByDescending(x => x.MeanPopulationQuality)
                .ThenByDescending(x => x.LastObservedDate, StringComparer.Ordinal)
                .Take(NormalizationLearnerLongTermLimit)
                .ToDictionary(x => x.HypothesisKey, StringComparer.Ordinal);
            changed = true;
        }

        if (changed && originalAtCapacity is not null
            && !NormalizationModelContentChanged(originalAtCapacity, observations))
            changed = false;

        var pendingRows = pending.Finish(considered, observations, out var pendingChanged);
        changed |= pendingChanged;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"LEARNING_CAPACITY key={NormalizationLearnerLongTermStorageKey} active={observations.Count} pending={pendingRows.Length} pendingChanged={pendingChanged} day={todayText} resumed={pending.Resumed} promoted={pending.Promoted}");
#endif
        if (context is not null && !readFailed && !changed && !schemaMismatch && legacy is not null)
            LearningDocument<NormalizationLearnerLongTermState>.Migrate(context, NormalizationLearnerLongTermStorageKey, legacy, priorRevision);
        if (context is not null && !readFailed && (changed || schemaMismatch))
        {
            try
            {
                var state = new NormalizationLearnerLongTermState(
                    NormalizationLearnerLongTermSchemaVersion,
                    "normalization_learner_v12_verified_external_structural_support",
                    DateTimeOffset.Now,
                    observations.Values.OrderBy(x => x.HypothesisKey, StringComparer.Ordinal).ToArray(), pendingRows);
                var verified = LearningDocument<NormalizationLearnerLongTermState>.Save(context, NormalizationLearnerLongTermStorageKey, state, priorRevision);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (!verified)
                    WriteDeveloperLog($"NORMALIZATION_LEARNER_LONGTERM_MEMORY result=WRITE_UNVERIFIED loaded={loaded} stored={observations.Count} schemaMismatch={schemaMismatch}");
#endif
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_LONGTERM_MEMORY result=WRITE_ERROR type={ex.GetType().Name} loaded={loaded} stored={observations.Count} productionMutation=False");
                #endif
            }
        }

        var snapshots = new Dictionary<string, NormalizationLearnerLongTermSnapshot>(StringComparer.Ordinal);
        foreach (var item in observations.Values)
        {
            var days = Math.Max(1, item.DistinctObservationDays);
            var divisor = Math.Max(1, days - 1);
            var confidenceStd = days <= 1 ? 0.0d : Math.Sqrt(Math.Max(0.0d, item.M2Confidence / divisor));
            var roleStd = days <= 1 ? 0.0d : Math.Sqrt(Math.Max(0.0d, item.M2RoleFitness / divisor));
            var qualityStd = days <= 1 ? 0.0d : Math.Sqrt(Math.Max(0.0d, item.M2PopulationQuality / divisor));
            var featureDrift = Math.Clamp((confidenceStd + roleStd + qualityStd) / 0.90d, 0.0d, 1.0d);
            var transitionBase = Math.Max(1, days - 1);
            var relationDrift = Math.Min(1.0d, item.RelationChangeDays / (double)transitionBase);
            var issueDrift = Math.Min(1.0d, item.QualityIssueChangeDays / (double)transitionBase);
            var consistency = Math.Clamp(1.0d - (featureDrift * 0.60d + relationDrift * 0.20d + issueDrift * 0.20d), 0.0d, 1.0d);
            var maturity = Math.Min(1.0d, Math.Sqrt(days / 7.0d));
            var structuralLevel = Math.Clamp((item.MeanConfidence + item.MeanRoleFitness + item.MeanPopulationQuality) / 3.0d, 0.0d, 1.0d);
            var externalSupportAvailable = item.MeanExternalStructuralSupport > 0.0d;
            var externalStructuralLevel = Math.Clamp(item.MeanExternalStructuralSupport * (0.50d + 0.50d * item.MeanExternalProviderReliability), 0.0d, 1.0d);
            var combinedStructuralLevel = externalSupportAvailable
                ? Math.Clamp(structuralLevel * 0.88d + externalStructuralLevel * 0.12d, 0.0d, 1.0d)
                : structuralLevel;
            var riskLevel = Math.Clamp((item.MeanCollisionRate + item.MeanBoundaryIntrusion) / 2.0d, 0.0d, 1.0d);
            var reliability = Math.Clamp((combinedStructuralLevel * 0.65d + consistency * 0.35d) * (0.45d + maturity * 0.55d) * (1.0d - riskLevel * 0.35d), 0.0d, 1.0d);
            var stage = days < 3 ? "collecting"
                : consistency < 0.55d ? "drifting"
                : reliability >= 0.72d ? "stable"
                : "observed";

            snapshots[item.HypothesisKey] = new NormalizationLearnerLongTermSnapshot(
                item.HypothesisKey, days, item.MeanConfidence, item.MeanRoleFitness, item.MeanPopulationQuality,
                item.MeanCollisionRate, item.MeanBoundaryIntrusion, consistency, reliability, stage,
                item.LastRelation, item.LastQualityIssue, item.MeanExternalStructuralSupport, item.MeanExternalProviderReliability);
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var maxDays = snapshots.Count == 0 ? 0 : snapshots.Values.Max(x => x.DistinctObservationDays);
        var stable = snapshots.Values.Count(x => string.Equals(x.Stage, "stable", StringComparison.Ordinal));
        var drifting = snapshots.Values.Count(x => string.Equals(x.Stage, "drifting", StringComparison.Ordinal));
        var meanReliability = snapshots.Count == 0 ? 0.0d : snapshots.Values.Average(x => x.Reliability);
        WriteDeveloperLog($"NORMALIZATION_LEARNER_LONGTERM_MEMORY result=OK loaded={loaded} stored={snapshots.Count} maxDays={maxDays} stable={stable} drifting={drifting} meanReliability={meanReliability:0.000} changed={changed} schema={NormalizationLearnerLongTermSchemaVersion} logic=normalization_learner_v11_persistent_daily_features_external_structural_support sameDayInflation=False decisionMutation=False shadowOnly=False promotionConsumer=True productionMutation=strict_promotion_only canonicalMutation=eligible_aliases_only scoreMutation=via_canonical_identity evidenceMutation=via_canonical_identity");
        #endif
        return snapshots;
    }

    internal static Dictionary<string, NormalizationLearnerHypothesisSnapshot> ObserveNormalizationLearnerHypotheses(
        DateOnly observationDate,
        IEnumerable<NormalizationLearnerHypothesisSignal> currentSignals)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;

        var todayText = observationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var observations = new Dictionary<string, NormalizationLearnerHypothesisObservation>(StringComparer.Ordinal);
        var pending = new PendingLearningRows<NormalizationLearnerHypothesisObservation>(NormalizationLearnerHypothesisLimit, static x => x.HypothesisKey, static x => x.LastObservedDate);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var loaded = 0;
#endif
        var readFailed = false;
        LegacyLearning<NormalizationLearnerHypothesisState>? legacy = null;
        long? priorRevision = null;
        var schemaMismatch = false;

        if (context is not null)
        {
            try
            {
                var state = LearningDocument<NormalizationLearnerHypothesisState>.Read(context, NormalizationLearnerHypothesisStorageKey, out priorRevision, out legacy);
                if (state is not null)
                {
                    foreach (var item in state.Observations ?? Array.Empty<NormalizationLearnerHypothesisObservation>())
                    {
                        if (string.IsNullOrWhiteSpace(item.HypothesisKey) || item.DistinctObservationDays <= 0)
                            continue;
                        observations[item.HypothesisKey] = item;
                    }
                    pending.Load(state.Pending, observations);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                    loaded = observations.Count;
#endif
                }
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                readFailed = true;
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_HYPOTHESIS_MEMORY result=LOAD_ERROR type={ex.GetType().Name} action=skip_write");
                #endif
            }
        }

        // 処理条件 — The cap can drop every tentative new item. Retain the prior canonical content so a no-op
        // truncation is not mistaken for a new learning day.
        var originalAtCapacity = observations.Count >= NormalizationLearnerHypothesisLimit
            ? new Dictionary<string, NormalizationLearnerHypothesisObservation>(observations, StringComparer.Ordinal)
            : null;
        var changed = false;
        foreach (var signal in BestLearningSignals(currentSignals,
            static x => (x.HypothesisKey, x.LearnedWork, x.Confidence, x.RoleFitness)))
        {
            var isValidated = string.Equals(signal.Decision, "validated", StringComparison.Ordinal);
            var isRejected = signal.Decision.StartsWith("rejected_", StringComparison.Ordinal);
            var isDeferred = !isValidated && !isRejected;

            pending.ObserveAgain(signal.HypothesisKey, observations);
            if (observations.TryGetValue(signal.HypothesisKey, out var existing))
            {
                if (string.CompareOrdinal(todayText, existing.LastObservedDate) > 0)
                {
                    observations[signal.HypothesisKey] = existing with
                    {
                        LastObservedDate = todayText,
                        DistinctObservationDays = existing.DistinctObservationDays + 1,
                        ValidatedDays = existing.ValidatedDays + (isValidated ? 1 : 0),
                        DeferredDays = existing.DeferredDays + (isDeferred ? 1 : 0),
                        RejectedDays = existing.RejectedDays + (isRejected ? 1 : 0),
                        ConfidenceEwma = existing.ConfidenceEwma * 0.70d + signal.Confidence * 0.30d,
                        RoleFitnessEwma = existing.RoleFitnessEwma * 0.70d + signal.RoleFitness * 0.30d,
                        LastDecision = signal.Decision,
                        LastRelation = signal.RelationToCurrent,
                        MaxDistinctCanonicalWorks = Math.Max(existing.MaxDistinctCanonicalWorks, signal.DistinctCanonicalWorks)
                    };
                    changed = true;
                }
                else if (string.Equals(todayText, existing.LastObservedDate, StringComparison.Ordinal))
                {
                    // 処理条件 — Same-day rerenders never fabricate additional learning days. Only the freshest same-day quality
                    // state is retained for tomorrow's comparison.
                    var updated = existing with
                    {
                        ConfidenceEwma = Math.Max(existing.ConfidenceEwma, signal.Confidence),
                        RoleFitnessEwma = Math.Max(existing.RoleFitnessEwma, signal.RoleFitness),
                        LastDecision = signal.Decision,
                        LastRelation = signal.RelationToCurrent,
                        MaxDistinctCanonicalWorks = Math.Max(existing.MaxDistinctCanonicalWorks, signal.DistinctCanonicalWorks)
                    };
                    if (!object.Equals(updated, existing))
                    {
                        observations[signal.HypothesisKey] = updated;
                        changed = true;
                    }
                }
            }
            else
            {
                observations[signal.HypothesisKey] = new NormalizationLearnerHypothesisObservation(
                    signal.HypothesisKey, signal.Kind, signal.LearnedWork, todayText, todayText, 1,
                    isValidated ? 1 : 0, isDeferred ? 1 : 0, isRejected ? 1 : 0,
                    signal.Confidence, signal.RoleFitness, signal.Decision, signal.RelationToCurrent,
                    signal.DistinctCanonicalWorks);
                changed = true;
            }
        }

        var considered = observations;
        if (observations.Count > NormalizationLearnerHypothesisLimit)
        {
            observations = observations.Values
                .OrderByDescending(x => x.DistinctObservationDays)
                .ThenByDescending(x => x.ValidatedDays)
                .ThenByDescending(x => x.ConfidenceEwma)
                .ThenByDescending(x => x.LastObservedDate, StringComparer.Ordinal)
                .Take(NormalizationLearnerHypothesisLimit)
                .ToDictionary(x => x.HypothesisKey, StringComparer.Ordinal);
            changed = true;
        }

        if (changed && originalAtCapacity is not null
            && !NormalizationModelContentChanged(originalAtCapacity, observations))
            changed = false;

        var pendingRows = pending.Finish(considered, observations, out var pendingChanged);
        changed |= pendingChanged;
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        WriteDeveloperLog($"LEARNING_CAPACITY key={NormalizationLearnerHypothesisStorageKey} active={observations.Count} pending={pendingRows.Length} pendingChanged={pendingChanged} day={todayText} resumed={pending.Resumed} promoted={pending.Promoted}");
#endif
        if (context is not null && !readFailed && !changed && !schemaMismatch && legacy is not null)
            LearningDocument<NormalizationLearnerHypothesisState>.Migrate(context, NormalizationLearnerHypothesisStorageKey, legacy, priorRevision);
        if (context is not null && !readFailed && (changed || schemaMismatch))
        {
            try
            {
                var state = new NormalizationLearnerHypothesisState(
                    NormalizationLearnerHypothesisSchemaVersion,
                    "normalization_learner_v5_hypothesis_survival",
                    DateTimeOffset.Now,
                    observations.Values.OrderBy(x => x.HypothesisKey, StringComparer.Ordinal).ToArray(), pendingRows);
                var verified = LearningDocument<NormalizationLearnerHypothesisState>.Save(context, NormalizationLearnerHypothesisStorageKey, state, priorRevision);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                if (!verified)
                    WriteDeveloperLog($"NORMALIZATION_LEARNER_HYPOTHESIS_MEMORY result=WRITE_UNVERIFIED loaded={loaded} stored={observations.Count} schemaMismatch={schemaMismatch}");
#endif
            }
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            catch (Exception ex)
            #else
            catch (Exception)
            #endif
            {
                #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_LEARNER_HYPOTHESIS_MEMORY result=WRITE_ERROR type={ex.GetType().Name} loaded={loaded} stored={observations.Count} productionMutation=False");
                #endif
            }
        }

        var snapshots = new Dictionary<string, NormalizationLearnerHypothesisSnapshot>(StringComparer.Ordinal);
        foreach (var item in observations.Values)
        {
            var days = Math.Max(1, item.DistinctObservationDays);
            var validatedRatio = item.ValidatedDays / (double)days;
            var rejectedRatio = item.RejectedDays / (double)days;
            var decisionConsistency = Math.Max(item.ValidatedDays, Math.Max(item.DeferredDays, item.RejectedDays)) / (double)days;
            var relationPenalty = string.Equals(item.LastRelation, "conflict", StringComparison.Ordinal) ? 0.15d : 0.0d;
            var genericityPenalty = item.MaxDistinctCanonicalWorks >= 4 ? 0.18d : item.MaxDistinctCanonicalWorks >= 2 ? 0.06d : 0.0d;
            var stability = Math.Clamp(
                item.ConfidenceEwma * 0.30d
                + item.RoleFitnessEwma * 0.30d
                + decisionConsistency * 0.20d
                + validatedRatio * 0.20d
                - rejectedRatio * 0.25d
                - relationPenalty
                - genericityPenalty,
                0.0d, 1.0d);

            string stage;
            if (days >= 3 && rejectedRatio >= 0.50d)
                stage = "persistent_reject";
            else if (days >= 2 && item.ValidatedDays > 0 && item.RejectedDays > 0)
                stage = "contested";
            else if (days >= 3 && item.ValidatedDays >= 2 && validatedRatio >= 0.67d
                && item.RejectedDays == 0 && stability >= 0.72d)
                stage = "survivor";
            else
                stage = "collecting";

            snapshots[item.HypothesisKey] = new NormalizationLearnerHypothesisSnapshot(
                item.HypothesisKey, days, item.ValidatedDays, item.DeferredDays, item.RejectedDays,
                item.ConfidenceEwma, item.RoleFitnessEwma, stability, stage, item.LastDecision, item.LastRelation);
        }

#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        var maxDays = snapshots.Count == 0 ? 0 : snapshots.Values.Max(x => x.DistinctObservationDays);
        var survivor = snapshots.Values.Count(x => string.Equals(x.Stage, "survivor", StringComparison.Ordinal));
        var contested = snapshots.Values.Count(x => string.Equals(x.Stage, "contested", StringComparison.Ordinal));
        var persistentReject = snapshots.Values.Count(x => string.Equals(x.Stage, "persistent_reject", StringComparison.Ordinal));
        WriteDeveloperLog($"NORMALIZATION_LEARNER_HYPOTHESIS_MEMORY result=OK loaded={loaded} stored={snapshots.Count} maxDays={maxDays} survivors={survivor} contested={contested} persistentReject={persistentReject} changed={changed} schema={NormalizationLearnerHypothesisSchemaVersion} logic=normalization_learner_v5_hypothesis_survival sameDayInflation=False shadowOnly=False promotionConsumer=True productionMutation=strict_promotion_only canonicalMutation=eligible_aliases_only scoreMutation=via_canonical_identity evidenceMutation=via_canonical_identity");
        #endif

        return snapshots;
    }

    internal static IReadOnlyDictionary<string, AIrhythmNormalizationPromotionEntry> GetNormalizationPromotions()
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new Dictionary<string, AIrhythmNormalizationPromotionEntry>(StringComparer.Ordinal);
        try
        {
            var stored = context.Storage.Get(NormalizationPromotionStorageNamespace, NormalizationPromotionStorageKey);
            var json = stored.Succeeded ? stored.Value?.Value?.ToString() : null;
            if (string.IsNullOrWhiteSpace(json))
                return new Dictionary<string, AIrhythmNormalizationPromotionEntry>(StringComparer.Ordinal);
            var state = JsonSerializer.Deserialize<AIrhythmNormalizationPromotionState>(json, JsonOptions);
            if (state is null || state.SchemaVersion != NormalizationPromotionSchemaVersion
                || !string.Equals(state.LogicVersion, NormalizationPromotionLogicVersion, StringComparison.Ordinal))
                return new Dictionary<string, AIrhythmNormalizationPromotionEntry>(StringComparer.Ordinal);
            return ProjectNormalizationPromotions(state);
        }
        catch
        {
            return new Dictionary<string, AIrhythmNormalizationPromotionEntry>(StringComparer.Ordinal);
        }
    }

    private static IReadOnlyDictionary<string, AIrhythmNormalizationPromotionEntry> ProjectNormalizationPromotions(AIrhythmNormalizationPromotionState state)
        => (state.Entries ?? Array.Empty<AIrhythmNormalizationPromotionEntry>())
                .Where(x => !string.IsNullOrWhiteSpace(x.AliasKey) && !string.IsNullOrWhiteSpace(x.LearnedWork))
                .GroupBy(x => x.AliasKey, StringComparer.Ordinal)
                .Where(g => g.Select(x => x.LearnedWork).Distinct(StringComparer.Ordinal).Count() == 1)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.PromotedAt).First(), StringComparer.Ordinal);

    // Compare the complete persisted evidence except for timestamps assigned by this very operation.
    // A removed alias, changed hypothesis/strength/day count, or changed provenance requires a real commit.
    internal static bool NormalizationPromotionContentEquals(AIrhythmNormalizationPromotionState previous,
        IReadOnlyList<AIrhythmNormalizationPromotionEntry> next)
        => previous.SchemaVersion == NormalizationPromotionSchemaVersion
            && string.Equals(previous.LogicVersion, NormalizationPromotionLogicVersion, StringComparison.Ordinal)
            && previous.Entries is not null && previous.Entries.Length == next.Count
            && previous.Entries.OrderBy(x => x.AliasKey, StringComparer.Ordinal)
                .Zip(next, (oldEntry, newEntry) => (oldEntry with { PromotedAt = newEntry.PromotedAt }) == newEntry)
                .All(equal => equal);

    internal static IReadOnlyDictionary<string, AIrhythmNormalizationPromotionEntry>? UpdateNormalizationPromotions(IEnumerable<AIrhythmNormalizationPromotionSignal> signals)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null) return null;
        var now = DateTimeOffset.Now;
        var entries = signals
            .Where(x => !string.IsNullOrWhiteSpace(x.AliasKey) && !string.IsNullOrWhiteSpace(x.LearnedWork))
            .GroupBy(x => x.AliasKey, StringComparer.Ordinal)
            .Where(g => g.Select(x => x.LearnedWork).Distinct(StringComparer.Ordinal).Count() == 1)
            .Select(g => g.OrderByDescending(x => x.Confidence).First())
            .Select(x => new AIrhythmNormalizationPromotionEntry(
                x.AliasKey, x.LearnedWork, x.HypothesisKey, x.Confidence, x.ObservationDays, x.LongTermDays, now, x.IndependentFamilyEvidence))
            .OrderBy(x => x.AliasKey, StringComparer.Ordinal)
            .ToArray();
        try
        {
            var stored = context.Storage.Get(NormalizationPromotionStorageNamespace, NormalizationPromotionStorageKey);
            if (!stored.Succeeded && stored.Error?.Code != TvAirErrorCode.EntityNotFound)
                return null;
            var priorJson = stored.Succeeded ? stored.Value?.Value?.ToString() : null;
            if (stored.Succeeded && string.IsNullOrWhiteSpace(priorJson))
                return null;
            var prior = string.IsNullOrWhiteSpace(priorJson) ? null
                : JsonSerializer.Deserialize<AIrhythmNormalizationPromotionState>(priorJson, JsonOptions);
            if (prior is not null && NormalizationPromotionContentEquals(prior, entries))
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                WriteDeveloperLog($"NORMALIZATION_PROMOTION_MEMORY result=UNCHANGED active={entries.Length} writeSkipped=True scope=exact_evidence");
#endif
                return ProjectNormalizationPromotions(prior);
            }
            var state = new AIrhythmNormalizationPromotionState(
                NormalizationPromotionSchemaVersion, NormalizationPromotionLogicVersion, now, entries);
            var json = JsonSerializer.Serialize(state, JsonOptions);
            var written = context.Storage.Set(NormalizationPromotionStorageNamespace, NormalizationPromotionStorageKey,
                json, expectedRevision: stored.Succeeded ? stored.Value?.Revision : null);
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"NORMALIZATION_PROMOTION_MEMORY result={(written.Succeeded ? "OK" : "WRITE_FAILED")} active={entries.Length} schema={NormalizationPromotionSchemaVersion} logic={NormalizationPromotionLogicVersion} rollback=replace_with_current_strict_consensus provenance=True");
            #endif
            if (written.Succeeded && string.Equals(written.Value?.Value?.ToString(), json, StringComparison.Ordinal))
                return ProjectNormalizationPromotions(state);
        }
        #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
        #else
        catch (Exception)
        #endif
        {
            #if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"NORMALIZATION_PROMOTION_MEMORY result=WRITE_ERROR type={ex.GetType().Name}");
            #endif
        }
        // Failed or unverified writes are never used as production identity evidence.
        return null;
    }

}
