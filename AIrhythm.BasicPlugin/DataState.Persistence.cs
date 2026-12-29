namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    public static void InvalidateForAction(string reason)
        => Invalidate(reason);

    public static async Task<AIrhythmSaveResult> BackupPersistentDataAsync(string currentWindowId, CancellationToken cancellationToken)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new(false, "バックアップできませんでした");

        try
        {
            var picked = await context.PathPicker.PickFolderAsync(new PluginFolderPickerRequest
            {
                Title = "AI-rhythm バックアップの保存先を選択",
                OwnerWindowId = string.IsNullOrWhiteSpace(currentWindowId) ? null : currentWindowId
            }, cancellationToken).ConfigureAwait(false);
            if (picked.Cancelled)
                return new(true, string.Empty, Changed: false);
            if (!picked.Accepted || string.IsNullOrWhiteSpace(picked.SelectedPath))
                return new(false, picked.Message ?? "保存先を選択できませんでした");

            var payload = CapturePersistentStorage(context);
            // A backup must represent one stable set of values. A second complete read catches
            // concurrent updates or disappearing keys, instead of emitting a valid hash of a
            // partial, internally inconsistent capture.
            if (!SamePersistentStorage(payload, CapturePersistentStorage(context)))
                throw new InvalidOperationException("Persistent storage changed during backup capture");
            if (!ValidateBackupPayload(payload))
                throw new InvalidDataException("Backup contains an unreadable item");
            var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson))).ToLowerInvariant();
            var envelope = new AIrhythmBackupEnvelope(
                BackupFormatVersion,
                AIrhythmIdentity.DisplayName,
                AIrhythmIdentity.Version,
                DateTimeOffset.Now,
                payloadJson,
                hash);
            var backupJson = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonOptions) { WriteIndented = true });
            var fileName = $"AI-rhythm_backup_{DateTime.Now:yyyyMMdd_HHmmss}.json";
            var destination = Path.Combine(picked.SelectedPath, fileName);
            var temp = destination + ".tmp";
            await File.WriteAllTextAsync(temp, backupJson, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temp, destination, overwrite: true);
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent data backup result=OK file={Path.GetFileName(destination)} namespaces={payload.Storage.Count} items={payload.Storage.Sum(x => x.Value.Count)} format={BackupFormatVersion}");
#endif
            return new(true, $"バックアップしました: {Path.GetFileName(destination)}", Changed: true);
        }
        catch (OperationCanceledException)
        {
            return new(true, string.Empty, Changed: false);
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
#else
        catch (Exception)
#endif
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent data backup result=ERROR type={ex.GetType().Name}");
#endif
            return new(false, "バックアップできませんでした");
        }
    }

    public static async Task<AIrhythmSaveResult> RestorePersistentDataAsync(string currentWindowId, CancellationToken cancellationToken)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new(false, "復元できませんでした");

        try
        {
            var picked = await context.PathPicker.PickFileAsync(new PluginFilePickerRequest
            {
                Title = "AI-rhythm バックアップを選択",
                OwnerWindowId = string.IsNullOrWhiteSpace(currentWindowId) ? null : currentWindowId,
                Filters = new[]
                {
                    new PluginFileFilter { Label = "AI-rhythm バックアップ", Patterns = new[] { "AI-rhythm_backup_*.json", "*.json" } }
                }
            }, cancellationToken).ConfigureAwait(false);
            if (picked.Cancelled)
                return new(true, string.Empty, Changed: false);
            if (!picked.Accepted || string.IsNullOrWhiteSpace(picked.SelectedPath))
                return new(false, picked.Message ?? "バックアップを選択できませんでした");

            var json = await File.ReadAllTextAsync(picked.SelectedPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<AIrhythmBackupEnvelope>(json, JsonOptions);
            if (envelope is null
                || envelope.FormatVersion != BackupFormatVersion
                || !string.Equals(envelope.Product, AIrhythmIdentity.DisplayName, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(envelope.PayloadJson)
                || string.IsNullOrWhiteSpace(envelope.PayloadSha256))
                return new(false, "AI-rhythmの対応するバックアップではありません");

            var actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(envelope.PayloadJson))).ToLowerInvariant();
            if (!string.Equals(actualHash, envelope.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                return new(false, "バックアップの整合性を確認できませんでした");

            var payload = JsonSerializer.Deserialize<AIrhythmBackupPayload>(envelope.PayloadJson, JsonOptions);
            if (payload?.Storage is null || !ValidateBackupPayload(payload))
                return new(false, "バックアップの内容を確認できませんでした");

            lock (ReservationCommandGate)
            lock (RecordingFactsPersistenceGate)
            {
                if (!ReplacePersistentStorage(context, payload, out var restoreError))
                    return new(false, string.IsNullOrWhiteSpace(restoreError) ? "復元できませんでした" : restoreError);

                ResetPersistentCachesAfterStorageChange();
                Invalidate("PersistentDataRestored");
            }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent data restore result=OK file={Path.GetFileName(picked.SelectedPath)} namespaces={payload.Storage.Count} items={payload.Storage.Sum(x => x.Value.Count)} format={envelope.FormatVersion} sourceVersion={envelope.ProductVersion}");
#endif
            return new(true, "バックアップから復元しました", Changed: true);
        }
        catch (OperationCanceledException)
        {
            return new(true, string.Empty, Changed: false);
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
#else
        catch (Exception)
#endif
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent data restore result=ERROR type={ex.GetType().Name}");
#endif
            return new(false, "復元できませんでした");
        }
    }

    public static AIrhythmSaveResult ResetAccumulatedData()
    {
        lock (ReservationCommandGate)
        lock (RecordingFactsPersistenceGate) return ResetAccumulatedDataCore();
    }

    private static AIrhythmSaveResult ResetAccumulatedDataCore()
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new(false, "蓄積データをリセットできませんでした");

        try
        {
            var resetAt = DateTimeOffset.Now;
            var previous = CapturePersistentStorage(context);
            var empty = JsonSerializer.Serialize(Array.Empty<object>(), JsonOptions);
            var emptyUserModel = JsonSerializer.Serialize(new AIrhythmLearnedUserModelState(
                LearnedUserModelSchemaVersion, 0, resetAt, Array.Empty<string>(),
                new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>(),
                new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>(),
                Array.Empty<string>(), ContributorLogicVersion, BasePreferenceLogicVersion), JsonOptions);
            var zeroUsage = JsonSerializer.Serialize(new AIrhythmUsageCounterState(0, Version: 4, RecordingAccountingStart: resetAt,
                CountedRecordingKeys: Array.Empty<string>()), JsonOptions);
            var marker = JsonSerializer.Serialize(new AIrhythmDataResetMarker(resetAt), JsonOptions);

            foreach (var storageNamespace in new[] { RecordingFactStorageNamespace, ArchiveNamespace, RecoveryAttemptStorageNamespace, RecoveryLookupStorageNamespace, NormalizationLearnerStorageNamespace, NormalizationPromotionStorageNamespace })
            {
                foreach (var key in context.Storage.ListKeys(storageNamespace).ToArray())
                {
                    var deleted = context.Storage.Delete(storageNamespace, key, expectedRevision: null);
                    if (!deleted.Succeeded)
                    {
                        ReplacePersistentStorage(context, previous, out _);
                        return new(false, "蓄積データをリセットできませんでした");
                    }
                }
            }
            foreach (var key in new[] { ExternalManualRefreshDateStorageKey, ExternalProviderOutcomeStorageKey, AIrhythmExternalLookupAdapter.OversizedEpisodeStorageKey })
            {
                if (!context.Storage.Exists(ExternalLookupRuntimeStorageNamespace, key)) continue;
                if (context.Storage.Delete(ExternalLookupRuntimeStorageNamespace, key, expectedRevision: null).Succeeded) continue;
                ReplacePersistentStorage(context, previous, out _);
                return new(false, "蓄積データをリセットできませんでした");
            }

            var writes = new[]
            {
                context.Storage.Set("rhythmSearch", "recent", empty, expectedRevision: null),
                context.Storage.Set("rhythmSearch", "interestSignals", empty, expectedRevision: null),
                context.Storage.Set(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey, emptyUserModel, expectedRevision: null),
                context.Storage.Set("usage", "totals", zeroUsage, expectedRevision: null),
                context.Storage.Set(DataLifecycleStorageNamespace, DataResetCutoffStorageKey, marker, expectedRevision: null)
            };
            if (writes.Any(x => !x.Succeeded))
            {
                ReplacePersistentStorage(context, previous, out _);
                return new(false, "蓄積データをリセットできませんでした");
            }

            ResetPersistentCachesAfterStorageChange();
            SetDataResetCutoffCache(resetAt);
            lock (Gate)
            {
                _usageTotals = default;
                _usageRecordingAccountingStart = resetAt;
                UsageCountedRecordingKeys.Clear();
                _usageRecordingLedgerRevision = 0;
                _usageTotalsInitialized = true;
                _usageTotalsDirty = false;
            }
            Invalidate("AccumulatedDataReset");
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent accumulated data reset result=OK resetAt={resetAt:O} policy=start_new_epoch_settings_preserved");
#endif
            return new(true, "今この時点から新しく蓄積を開始します", Changed: true);
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        catch (Exception ex)
#else
        catch (Exception)
#endif
        {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
            WriteDeveloperLog($"persistent accumulated data reset result=ERROR type={ex.GetType().Name}");
#endif
            return new(false, "蓄積データをリセットできませんでした");
        }
    }

    private static AIrhythmBackupPayload CapturePersistentStorage(ITvAirPluginRuntimeContext context)
    {
        if (!FlushRecoveryOriginConfirmations(context))
            throw new InvalidOperationException("Recovery reservation origin confirmation is pending");
        var storage = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        CaptureFixedStorage(context, storage, "settings", new[] { "main" });
        CaptureFixedStorage(context, storage, "usage", new[] { "totals" });
        CaptureFixedStorage(context, storage, "rhythmSearch", new[] { "recent", "interestSignals", LearnedUserModelStorageKey });
        CaptureFixedStorage(context, storage, DataLifecycleStorageNamespace, new[] { DataResetCutoffStorageKey });
        CaptureFixedStorage(context, storage, ExternalLookupRuntimeStorageNamespace,
            new[] { ExternalManualRefreshDateStorageKey, ExternalProviderOutcomeStorageKey, AIrhythmExternalLookupAdapter.OversizedEpisodeStorageKey });
        CaptureAllStorageKeys(context, storage, RecoveryOriginStorageNamespace);
        CaptureAllStorageKeys(context, storage, RecordingFactStorageNamespace);
        CaptureAllStorageKeys(context, storage, ArchiveNamespace);
        CaptureAllStorageKeys(context, storage, RecoveryAttemptStorageNamespace);
        CaptureFixedStorage(context, storage, RecoveryLookupStorageNamespace, new[] { RecoveryLookupStorageKey });
        CaptureAllStorageKeys(context, storage, NormalizationLearnerStorageNamespace);
        CaptureFixedStorage(context, storage, NormalizationPromotionStorageNamespace, new[] { NormalizationPromotionStorageKey });
        return new AIrhythmBackupPayload(storage);
    }

    private static void CaptureFixedStorage(ITvAirPluginRuntimeContext context, Dictionary<string, Dictionary<string, string>> target, string storageNamespace, IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (!context.Storage.Exists(storageNamespace, key)) continue;
            var result = context.Storage.Get(storageNamespace, key);
            if (!result.Succeeded || result.Value?.Value is null)
                throw new InvalidOperationException("Stored backup item could not be read");
            if (!target.TryGetValue(storageNamespace, out var bucket))
                target[storageNamespace] = bucket = new Dictionary<string, string>(StringComparer.Ordinal);
            bucket[key] = result.Value.Value.ToString() ?? string.Empty;
        }
    }

    private static void CaptureAllStorageKeys(ITvAirPluginRuntimeContext context, Dictionary<string, Dictionary<string, string>> target, string storageNamespace)
    {
        foreach (var key in context.Storage.ListKeys(storageNamespace).OrderBy(x => x, StringComparer.Ordinal))
            CaptureFixedStorage(context, target, storageNamespace, new[] { key });
    }

    private static bool ValidateBackupPayload(AIrhythmBackupPayload payload)
    {
        var allowedNamespaces = new HashSet<string>(new[] { "settings", "usage", "rhythmSearch", RecoveryOriginStorageNamespace, RecordingFactStorageNamespace, ArchiveNamespace, RecoveryAttemptStorageNamespace, RecoveryLookupStorageNamespace, DataLifecycleStorageNamespace, ExternalLookupRuntimeStorageNamespace, NormalizationLearnerStorageNamespace, NormalizationPromotionStorageNamespace }, StringComparer.Ordinal);
        foreach (var pair in payload.Storage)
        {
            if (!allowedNamespaces.Contains(pair.Key) || pair.Value is null)
                return false;
            foreach (var item in pair.Value)
            {
                if (string.IsNullOrWhiteSpace(item.Key) || item.Value is null || item.Value.Length > BackupItemCharacters)
                    return false;
                try
                {
                    using var _ = JsonDocument.Parse(item.Value);
                    if (pair.Key == NormalizationLearnerStorageNamespace)
                        CheckLearningBackup(item.Key, item.Value);
                }
                catch { return false; }
                if (pair.Key == RecoveryOriginStorageNamespace)
                {
                    try { ParseRecoveryOrigin(item.Value); } catch { return false; }
                }
            }
        }
        return true;
    }

    private static bool ReplacePersistentStorage(ITvAirPluginRuntimeContext context, AIrhythmBackupPayload desired, out string error)
    {
        error = string.Empty;
        var before = CapturePersistentStorage(context);
        // Restoring learning data must not erase proven provenance for still-existing Host reservations.
        if (before.Storage.TryGetValue(RecoveryOriginStorageNamespace, out var existingOrigins))
        {
            if (!desired.Storage.TryGetValue(RecoveryOriginStorageNamespace, out var restoredOrigins))
                desired.Storage[RecoveryOriginStorageNamespace] = restoredOrigins = new(StringComparer.Ordinal);
            foreach (var pair in existingOrigins)
            {
                if (!restoredOrigins.TryGetValue(pair.Key, out var restored)
                    || ParseRecoveryOrigin(restored).ReservationId.Length == 0
                    || ParseRecoveryOrigin(pair.Value).ReservationId.Length > 0)
                    restoredOrigins[pair.Key] = pair.Value;
            }
        }
        if (desired.Storage.TryGetValue("rhythmSearch", out var desiredLearning))
            desiredLearning.Remove(RetiredCalibrationStorageKey);
        try
        {
            foreach (var storageNamespace in new[] { "settings", "usage", "rhythmSearch", RecoveryOriginStorageNamespace, RecordingFactStorageNamespace, ArchiveNamespace, RecoveryAttemptStorageNamespace, RecoveryLookupStorageNamespace, DataLifecycleStorageNamespace, ExternalLookupRuntimeStorageNamespace, NormalizationLearnerStorageNamespace, NormalizationPromotionStorageNamespace })
            {
                var desiredKeys = desired.Storage.TryGetValue(storageNamespace, out var desiredBucket)
                    ? new HashSet<string>(desiredBucket.Keys, StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                IEnumerable<string> currentKeys = storageNamespace == RecoveryOriginStorageNamespace || storageNamespace == ArchiveNamespace || storageNamespace == RecordingFactStorageNamespace || storageNamespace == RecoveryAttemptStorageNamespace || storageNamespace == NormalizationLearnerStorageNamespace
                    ? context.Storage.ListKeys(storageNamespace)
                    : storageNamespace switch
                    {
                        "settings" => new[] { "main" }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        "usage" => new[] { "totals" }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        "rhythmSearch" => new[] { "recent", "interestSignals", LearnedUserModelStorageKey, RetiredCalibrationStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        RecoveryLookupStorageNamespace => new[] { RecoveryLookupStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        NormalizationPromotionStorageNamespace => new[] { NormalizationPromotionStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        ExternalLookupRuntimeStorageNamespace => new[] { ExternalManualRefreshDateStorageKey, ExternalProviderOutcomeStorageKey, AIrhythmExternalLookupAdapter.OversizedEpisodeStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        _ => new[] { DataResetCutoffStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key))
                    };
                foreach (var key in currentKeys.ToArray())
                {
                    if (desiredKeys.Contains(key))
                        continue;
                    var deleted = context.Storage.Delete(storageNamespace, key, expectedRevision: null);
                    if (!deleted.Succeeded)
                        throw new InvalidOperationException($"delete:{storageNamespace}/{key}");
                }
                if (desiredBucket is null)
                    continue;
                foreach (var item in desiredBucket)
                {
                    var written = context.Storage.Set(storageNamespace, item.Key, item.Value, expectedRevision: null);
                    if (!written.Succeeded)
                        throw new InvalidOperationException($"write:{storageNamespace}/{item.Key}");
                }
            }
            // A completed write is not enough: verify the complete set, not merely each JSON's hash.
            if (!SamePersistentStorage(CapturePersistentStorage(context), desired))
                throw new InvalidOperationException("Restored storage did not match the backup");
            return true;
        }
        catch
        {
            var rolledBack = false;
            try
            {
                RestoreStorageSnapshot(context, before);
                rolledBack = SamePersistentStorage(CapturePersistentStorage(context), before);
            }
            catch { }
            error = rolledBack ? "復元できなかったため元のデータを保持しました"
                : "復元できませんでした。保存データを確認してください";
            return false;
        }
    }

    private static bool SamePersistentStorage(AIrhythmBackupPayload left, AIrhythmBackupPayload right)
    {
        if (left.Storage.Count != right.Storage.Count) return false;
        foreach (var source in left.Storage)
        {
            if (!right.Storage.TryGetValue(source.Key, out var other)
                || source.Value.Count != other.Count) return false;
            foreach (var entry in source.Value)
                if (!other.TryGetValue(entry.Key, out var value)
                    || !string.Equals(entry.Value, value, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static void RestoreStorageSnapshot(ITvAirPluginRuntimeContext context, AIrhythmBackupPayload snapshot)
    {
        foreach (var storageNamespace in new[] { "settings", "usage", "rhythmSearch", RecoveryOriginStorageNamespace, RecordingFactStorageNamespace, ArchiveNamespace, RecoveryAttemptStorageNamespace, RecoveryLookupStorageNamespace, DataLifecycleStorageNamespace, ExternalLookupRuntimeStorageNamespace, NormalizationLearnerStorageNamespace, NormalizationPromotionStorageNamespace })
        {
            IEnumerable<string> currentKeys = storageNamespace == RecoveryOriginStorageNamespace || storageNamespace == ArchiveNamespace || storageNamespace == RecordingFactStorageNamespace || storageNamespace == RecoveryAttemptStorageNamespace || storageNamespace == NormalizationLearnerStorageNamespace
                ? context.Storage.ListKeys(storageNamespace)
                : storageNamespace switch
                {
                    "settings" => new[] { "main" }.Where(key => context.Storage.Exists(storageNamespace, key)),
                    "usage" => new[] { "totals" }.Where(key => context.Storage.Exists(storageNamespace, key)),
                    "rhythmSearch" => new[] { "recent", "interestSignals", LearnedUserModelStorageKey, RetiredCalibrationStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                    RecoveryLookupStorageNamespace => new[] { RecoveryLookupStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                        NormalizationPromotionStorageNamespace => new[] { NormalizationPromotionStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                    ExternalLookupRuntimeStorageNamespace => new[] { ExternalManualRefreshDateStorageKey, ExternalProviderOutcomeStorageKey, AIrhythmExternalLookupAdapter.OversizedEpisodeStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key)),
                    _ => new[] { DataResetCutoffStorageKey }.Where(key => context.Storage.Exists(storageNamespace, key))
                };
            foreach (var key in currentKeys.ToArray())
                if (!context.Storage.Delete(storageNamespace, key, expectedRevision: null).Succeeded)
                    throw new InvalidOperationException("Original storage cannot be restored");
            if (!snapshot.Storage.TryGetValue(storageNamespace, out var bucket))
                continue;
            foreach (var item in bucket)
                if (!context.Storage.Set(storageNamespace, item.Key, item.Value, expectedRevision: null).Succeeded)
                    throw new InvalidOperationException("Original storage cannot be restored");
        }
    }

    private static void ResetPersistentCachesAfterStorageChange()
    {
        ClearLearnedUserModelReadCache();
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is not null) LoadRecoveryOrigins(context);
        if (context is not null)
        {
            // Derived indexes are excluded from backup. Never trust an index after replacement.
            try
            {
                foreach (var key in context.Storage.ListKeys(ProgrammeIndexNamespace).ToArray())
                    context.Storage.Delete(ProgrammeIndexNamespace, key);
            }
            catch (Exception ex) { ReportFailure(context, "programmeIndexReset", ex); }
        }
        AIrhythmExternalLookupAdapter.ResetOversizedEpisodeCache();
        AIrhythmRecommendationEngine.ClearContributorMetadataCache();
        AIrhythmRecommendationEngine.ClearNormalizationStructuralCandidates();
        lock (Gate)
        {
            _cachedSnapshot = null;
            _verifiedHostSnapshot = null;
            _lastSuccessfulSnapshot = null;
            _usageTotals = default;
            _usageTotalsInitialized = false;
            _usageTotalsDirty = false;
            _lastManualExternalRefreshDate = null;
            _lastManualExternalRefreshDateLoaded = false;
            UsageCountedRecordingKeys.Clear();
            ResetReservationHistoryLocked();
            _usageRecordingAccountingStart = default;
            _usageRecordingLedgerRevision = 0;
            RecordingFacts.Clear();
            ClearRecordingIndexes();
            RecordingFactsDirtyMonths.Clear();
            RecordingFactChunkRevisions.Clear();
            _recordingFactsGeneration = 0;
            RecoveryAttempts.Clear();
            RecoveryAttemptsByMonth.Clear();
            RecoveryMonthSourceRevisions.Clear();
            VerifiedLegacyRecoveryAliases.Clear();
            _recoveryLazyIndexed = false;
            _recoveryIndexedTotal = 0;
            _recoveryAttemptsLoaded = false;
            _recoveryLookupChecked = false;
            _verifiedRecoveryLookup = Array.Empty<AIrhythmRecoveryLookupEntry>();
            _recoveryDirtyMonths.Clear();
            _recordingFactsLoaded = false;
            _dataResetCutoff = null;
            _dataResetCutoffLoaded = false;
            _cacheGeneration++;
        }
    }

    public static AIrhythmSaveResult ResetLearningInformation()
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new(false, "学習情報をリセットできませんでした");

        try
        {
            var recentBefore = context.Storage.Get("rhythmSearch", "recent");
            var interestsBefore = context.Storage.Get("rhythmSearch", "interestSignals");
            var userModelBefore = context.Storage.Get(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey);
            var recentJson = recentBefore.Succeeded ? recentBefore.Value?.Value?.ToString() : null;
            var interestsJson = interestsBefore.Succeeded ? interestsBefore.Value?.Value?.ToString() : null;
            var userModelJson = userModelBefore.Succeeded ? userModelBefore.Value?.Value?.ToString() : null;
            var hasNormalizationLearning = context.Storage.ListKeys(NormalizationLearnerStorageNamespace).Any()
                || context.Storage.Exists(NormalizationPromotionStorageNamespace, NormalizationPromotionStorageKey);
            var hasProviderOutcomeLearning = context.Storage.Exists(ExternalLookupRuntimeStorageNamespace, ExternalProviderOutcomeStorageKey);
            var hasLearningInformation = HasStoredArrayItems(recentJson) || HasStoredArrayItems(interestsJson) || HasLearnedUserModel(userModelJson) || hasNormalizationLearning || hasProviderOutcomeLearning;
            if (!hasLearningInformation)
                return new(true, string.Empty, Changed: false);

            var empty = JsonSerializer.Serialize(Array.Empty<object>(), JsonOptions);
            var emptyUserModel = JsonSerializer.Serialize(new AIrhythmLearnedUserModelState(
                LearnedUserModelSchemaVersion, 0, DateTimeOffset.Now, Array.Empty<string>(),
                new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>(),
                new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>(),
                Array.Empty<string>(), ContributorLogicVersion, BasePreferenceLogicVersion), JsonOptions);
            var recent = context.Storage.Set("rhythmSearch", "recent", empty, expectedRevision: null);
            var interests = context.Storage.Set("rhythmSearch", "interestSignals", empty, expectedRevision: null);
            var userModel = context.Storage.Set(LearnedUserModelStorageNamespace, LearnedUserModelStorageKey, emptyUserModel, expectedRevision: null);
            if (!recent.Succeeded || !interests.Succeeded || !userModel.Succeeded)
                return new(false, recent.Error?.Message ?? interests.Error?.Message ?? userModel.Error?.Message ?? "学習情報をリセットできませんでした");
            RemoveRetiredCalibration(context);
            foreach (var storageNamespace in new[] { NormalizationLearnerStorageNamespace, NormalizationPromotionStorageNamespace })
                foreach (var key in context.Storage.ListKeys(storageNamespace).ToArray())
                    if (!context.Storage.Delete(storageNamespace, key, expectedRevision: null).Succeeded)
                        return new(false, "学習情報をリセットできませんでした");
            if (context.Storage.Exists(ExternalLookupRuntimeStorageNamespace, ExternalProviderOutcomeStorageKey)
                && !context.Storage.Delete(ExternalLookupRuntimeStorageNamespace, ExternalProviderOutcomeStorageKey, expectedRevision: null).Succeeded)
                return new(false, "学習情報をリセットできませんでした");

            ClearLearnedUserModelReadCache();
            Invalidate("LearningInformationReset");
            return new(true, string.Empty, Changed: true);
        }
        catch
        {
            return new(false, "学習情報をリセットできませんでした");
        }
    }

    private static bool HasLearnedUserModel(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var model = JsonSerializer.Deserialize<AIrhythmLearnedUserModelState>(json, JsonOptions);
            return model is not null && model.SchemaVersion == LearnedUserModelSchemaVersion && model.ObservationCount > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasStoredArrayItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0;
        }
        catch
        {
            return false;
        }
    }

    public static AIrhythmSaveResult SaveSettings(AIrhythmSettings settings, string? expectedRevision)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is null)
            return new(false, "設定を保存できませんでした");

        var normalized = new AIrhythmSettings(
            Math.Clamp(settings.Limit, 10, 30),
            settings.Preferred?.Trim() ?? string.Empty,
            settings.Excluded?.Trim() ?? string.Empty);
        try
        {
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            var current = context.Storage.Get("settings", "main");
            var currentJson = current.Succeeded ? current.Value?.Value?.ToString()?.Trim() : null;
            if (string.Equals(currentJson, json, StringComparison.Ordinal))
                return new(true, string.Empty, Changed: false);

            var expected = long.TryParse(expectedRevision, out var parsedRevision) ? parsedRevision : (long?)null;
            var result = context.Storage.Set("settings", "main", json, expected);
            if (result.Succeeded)
            {
                lock (Gate)
                {
                    _cachedSnapshot = null;
                    _cacheGeneration++;
                }
                return new(true, string.Empty, Changed: true);
            }
            return new(false, result.Error?.Message ?? "設定を保存できませんでした");
        }
        catch
        {
            return new(false, "設定を保存できませんでした");
        }
    }

    private static void HandleRuntimeEvent(string eventType, PluginEventEnvelope envelope)
    {
        ITvAirPluginRuntimeContext? context;
        lock (Gate) context = _runtimeContext;
        if (context is not null)
        {
            TvAirReservationDto? resolvedAddedReservation = null;
            if (string.Equals(eventType, "ReservationAdded", StringComparison.OrdinalIgnoreCase))
                resolvedAddedReservation = ResolveAddedReservation(context, envelope);
            // A matching in-flight recovery command may publish before the owner/ID projection is complete.
            // Defer event accounting; the next factual snapshot reconciles the committed reservation.
            if (resolvedAddedReservation is null || (!IsRecoveryReservation(resolvedAddedReservation)
                && !IsPendingRecoveryReservationEvent(resolvedAddedReservation)))
            {
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
                ObserveEvidenceCalibrationFromRuntimeEvent(context, eventType, envelope, resolvedAddedReservation);
#endif
                UpdateUsageTotalsFromRuntimeEvent(context, eventType, envelope);
            }
        }
        if (string.Equals(eventType, "PluginPermissionChanged", StringComparison.OrdinalIgnoreCase))
            RefreshExternalLookupCapability();
        Invalidate(eventType);
    }

}
