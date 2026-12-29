namespace AIrhythm.BasicPlugin;

internal static partial class AIrhythmDataState
{
    private static bool IsExistingReservation(TvAirReservationDto row)
        => !ContainsAny(row.Status, "cancel", "removed", "deleted", "取消", "削除");

    private sealed record BookingEvidence(string Key, string LegacyKey, string Airing, string ServiceKey, string SlotKey);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIrhythmRecordingFact, BookingEvidence> RecordedBookings = new();

    private static BookingEvidence BuildRecordedBooking(TvAirRecordingHistoryDto item, DateTimeOffset? creation)
        => new(RecordingSlotBookingIdentity(item, creation), $"reservation:{item.ReservationId}",
            RecordingEvidenceCausalIdentity(item),
            new AIrhythmServiceIdentity(item.NetworkId, item.TransportStreamId, item.ServiceId).ToString(),
            RecordingSlotBookingIdentity(item));

    private static BookingEvidence BookingFor(TvAirRecordingHistoryDto row)
    {
        // A history DTO may outlive provenance reconciliation. Cache only by immutable fact revision.
        AIrhythmRecordingFact? fact;
        lock (Gate) RecordingFacts.TryGetValue(UsageRecordingIdentity(row), out fact);
        return fact is null ? BuildRecordedBooking(row, null)
            : RecordedBookings.GetValue(fact, static value =>
                BuildRecordedBooking(FromRecordingFact(value), value.ReservationCreatedAt));
    }

    private static BookingEvidence[] CurrentBookingEvidence(IReadOnlyList<TvAirReservationDto> reservations,
        IReadOnlyList<TvAirRecordingHistoryDto> recordings)
    {
        var live = reservations.Where(IsExistingReservation).Where(AIrhythmPreferenceOriginPolicy.AllowsReservation)
            .Select(row => new BookingEvidence(ReservationLearningIdentity(row), LegacyReservationLearningIdentity(row),
                ReservationEvidenceCausalIdentityCore(row), new AIrhythmServiceIdentity(row.NetworkId, row.TransportStreamId, row.ServiceId).ToString(),
                ReservationSlotBookingIdentity(row)));
        // Finalized admitted facts carry verified original booking creation when available.
        var completed = recordings.Where(x => x.ResultFinalized && x.Succeeded)
            .Select(BookingFor);
        // Preserve exact legacy slot aliases transiently. A historical row with unknown
        // creation provenance is never rebound to a later booking merely by ID and station.
        return live.Concat(completed).Where(x => x.Key.Length > 0).Distinct().ToArray();
    }

    private static Dictionary<string, string>? ReadRetiredAiringBindings(string json)
    {
        // Only the retired Developer format is decoded here. Its mapping is never retained in the model or written back.
        if (!json.Contains("\"reservationAiringOrigins\"", StringComparison.OrdinalIgnoreCase)) return null;
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
            if (string.Equals(property.Name, "reservationAiringOrigins", StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.Null ? new(StringComparer.Ordinal)
                    : property.Value.Deserialize<Dictionary<string, string>>(JsonOptions) ?? new(StringComparer.Ordinal);
        return null;
    }

    private static void SubtractLearnedCredit(Dictionary<string, double> map, string? key, double weight)
    {
        var normalized = key ?? string.Empty;
        if (normalized.Length == 0 || weight <= 0 || !map.TryGetValue(normalized, out var current)) return;
        var nextWeight = current - weight;
        if (nextWeight <= 0.0000001d) map.Remove(normalized);
        else map[normalized] = nextWeight;
    }

    // Plan every re-key and debit before mutating a working model. A missing receipt is not permission
    // to subtract an estimated contribution from unrelated recordings or explicit interest signals.
    // Local to a single model transaction. Preserve ordinal prefix semantics even
    // if an older identifier or a contributor name contains its own separator.
    private sealed class ContributorLookup
    {
        private readonly Dictionary<string, List<string>> _groups = new(StringComparer.Ordinal);

        internal ContributorLookup(IEnumerable<string> keys)
        {
            foreach (var key in keys) Add(key);
        }

        internal void Add(string key)
        {
            var end = key.IndexOf('|');
            if (end < 0) return;
            var group = key[..end];
            if (!_groups.TryGetValue(group, out var rows)) _groups[group] = rows = new();
            rows.Add(key);
        }

        internal IEnumerable<string> Matching(string prefix)
        {
            var end = prefix.IndexOf('|');
            if (end < 0 || !_groups.TryGetValue(prefix[..end], out var rows)) yield break;
            foreach (var key in rows)
                if (key.StartsWith(prefix, StringComparison.Ordinal)) yield return key;
        }
    }

    private static bool ReconcileCurrentBookingEvidence(BookingEvidence[] evidence,
        IReadOnlyDictionary<string, string>? retiredBindings,
        HashSet<string> seen, HashSet<string> contributorSeen,
        Dictionary<string, AIrhythmBaseEvidenceLedgerEntry> baseLedger,
        Dictionary<string, string> contributorWorks,
        Dictionary<string, AIrhythmContributorEvidenceReceipt> contributorLedger,
        Dictionary<string, double> work, Dictionary<string, double> genre, Dictionary<string, double> terms,
        Dictionary<string, double> service, Dictionary<string, double> hour, Dictionary<string, double> contributors,
        ref long observationCount, out bool changed)
    {
        changed = retiredBindings is not null;
        var validKeys = evidence.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        // Do not allocate two full-history migration indexes on an ordinary refresh.
        Dictionary<string, string[]>? slotKeys = null;
        Dictionary<string, BookingEvidence[]>? legacy = null;
        var ids = seen.Concat(baseLedger.Keys).Concat(contributorSeen.Concat(contributorLedger.Keys).Concat(contributorWorks.Keys)
                .Where(x => x.StartsWith("observation:reservation:", StringComparison.Ordinal))
                .Select(x => x.IndexOf('|') > 0 ? x["observation:".Length..x.IndexOf('|')] : string.Empty))
            .Where(x => x.StartsWith("reservation:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (validKeys.Contains(id)) { targets[id] = id; continue; }
            if (id.StartsWith("reservation:booking:", StringComparison.Ordinal))
            {
                slotKeys ??= evidence.GroupBy(x => x.SlotKey, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.Key).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
                var matchesBySlot = slotKeys.GetValueOrDefault(id) ?? Array.Empty<string>();
                if (matchesBySlot.Length > 1) return false;
                targets[id] = matchesBySlot.Length == 1 ? matchesBySlot[0] : string.Empty;
                continue;
            }
            string legacyKey = id;
            string? airing = null;
            if (id.StartsWith("reservation:airing:", StringComparison.Ordinal))
            {
                airing = id;
                if (retiredBindings is null || !retiredBindings.TryGetValue(id, out var bound) || string.IsNullOrWhiteSpace(bound))
                { targets[id] = string.Empty; continue; }
                legacyKey = bound;
            }
            legacy ??= evidence.GroupBy(x => x.LegacyKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var possible = legacy.GetValueOrDefault(legacyKey) ?? Array.Empty<BookingEvidence>();
            var creditedService = baseLedger.GetValueOrDefault(id)?.ServiceKey;
            var matches = possible.Where(x => (airing is null || x.Airing == airing)
                && (string.IsNullOrWhiteSpace(creditedService) || x.ServiceKey == creditedService))
                .Select(x => x.Key).Distinct(StringComparer.Ordinal).ToArray();
            // A reused legacy ID without a unique occurrence cannot be silently assigned to a different programme.
            if (matches.Length > 1) return false;
            targets[id] = matches.Length == 1 ? matches[0] : string.Empty;
        }
        if (targets.All(x => x.Key == x.Value)) return true;
        ContributorLookup? receiptLookup = null;
        var debits = new Dictionary<Dictionary<string, double>, Dictionary<string, double>>();
        bool Debit(Dictionary<string, double> map, string? key, double amount)
        {
            if (!double.IsFinite(amount) || amount < 0) return false;
            if (amount == 0 || string.IsNullOrWhiteSpace(key)) return true;
            if (!debits.TryGetValue(map, out var values)) debits[map] = values = new(map.Comparer);
            var total = values.GetValueOrDefault(key) + amount;
            if (!map.TryGetValue(key, out var stored) || !double.IsFinite(stored) || stored + 0.0000001d < total) return false;
            values[key] = total;
            return true;
        }
        var baseActions = new List<(string Old, string New)>();
        var personActions = new List<(string Old, string New)>();
        var reservedBase = seen.Where(x => !targets.ContainsKey(x) || targets[x] == x).ToHashSet(StringComparer.Ordinal);
        var reservedPeople = contributorSeen.Where(x => !x.StartsWith("observation:reservation:", StringComparison.Ordinal)
            || (x.IndexOf('|') > 0 && targets.GetValueOrDefault(x["observation:".Length..x.IndexOf('|')]) == x["observation:".Length..x.IndexOf('|')]))
            .ToHashSet(StringComparer.Ordinal);
        var countRemoved = 0L;
        foreach (var id in ids.OrderBy(x => x.StartsWith("reservation:airing:", StringComparison.Ordinal) ? 0 : 1).ThenBy(x => x, StringComparer.Ordinal))
        {
            var target = targets[id];
            if (target == id) continue;
            if (seen.Contains(id))
            {
                if (!baseLedger.TryGetValue(id, out var credit)) return false;
                var move = target.Length > 0 && reservedBase.Add(target);
                if (!move)
                {
                    if (!Debit(work, credit.WorkKey, credit.Work) || !Debit(genre, credit.GenreKey, credit.Genre)
                        || !Debit(service, credit.ServiceKey, credit.Service) || !Debit(hour, credit.HourKey, credit.Hour)
                        || (credit.Terms > 0 && credit.TermKeys is null)
                        || (credit.TermKeys is not null && !credit.TermKeys.All(k => Debit(terms, k, credit.Terms)))) return false;
                    countRemoved++;
                }
                baseActions.Add((id, move ? target : string.Empty));
            }
            else if (baseLedger.ContainsKey(id)) return false; // inconsistent base receipt, do not guess the count
            var prefix = $"observation:{id}|";
            receiptLookup ??= new ContributorLookup(contributorSeen.Concat(contributorLedger.Keys)
                .Concat(contributorWorks.Keys).Distinct(StringComparer.Ordinal));
            foreach (var fact in receiptLookup.Matching(prefix))
            {
                if (!contributorSeen.Contains(fact) || !contributorLedger.TryGetValue(fact, out var credit)) return false;
                var person = fact[prefix.Length..];
                var destination = target.Length == 0 ? string.Empty : $"observation:{target}|{person}";
                var move = destination.Length > 0 && reservedPeople.Add(destination);
                if (!move && !Debit(contributors, person, credit.Weight)) return false;
                personActions.Add((fact, move ? destination : string.Empty));
            }
        }
        if (countRemoved > observationCount) return false;
        foreach (var (map, values) in debits)
            foreach (var (key, amount) in values) SubtractLearnedCredit(map, key, amount);
        foreach (var (oldId, newId) in baseActions)
        {
            var receipt = baseLedger[oldId];
            baseLedger.Remove(oldId);
            seen.Remove(oldId);
            if (newId.Length > 0) { baseLedger[newId] = receipt; seen.Add(newId); }
        }
        foreach (var (oldId, newId) in personActions)
        {
            var receipt = contributorLedger[oldId];
            var hasWork = contributorWorks.Remove(oldId, out var workKey);
            contributorLedger.Remove(oldId);
            contributorSeen.Remove(oldId);
            if (newId.Length > 0)
            {
                contributorLedger[newId] = receipt;
                contributorSeen.Add(newId);
                if (hasWork && workKey is not null) contributorWorks[newId] = workKey;
            }
        }
#if AIRHYTHM_DEVELOPER_DIAGNOSTICS
        if (baseActions.Count > 0)
        {
            var absent = baseActions.Count(action => targets[action.Old].Length == 0);
            WriteDeveloperLog($"USER_MODEL_BOOKING_DELTA unsupported={absent} merged={countRemoved - absent} migrated={baseActions.Count - countRemoved} before={observationCount} after={observationCount - countRemoved} stage=reconcile");
        }
#endif
        observationCount -= countRemoved;
        changed |= baseActions.Count > 0 || personActions.Count > 0;
        return true;
    }

    private static void PruneUnbackedRecoveryOrigins(ITvAirPluginRuntimeContext context,
        IReadOnlyList<TvAirReservationDto> reservations, IEnumerable<TvAirRecordingHistoryDto> recordings, DateTimeOffset snapshotStarted)
    {
        var facts = recordings.Where(x => x.ResultFinalized).ToArray();
        KeyValuePair<string, AIrhythmRecoveryReservationOrigin>[] obsolete;
        lock (Gate)
        {
            if (!ReferenceEquals(_runtimeContext, context)) return;
            obsolete = RecoveryOrigins.Where(pair => pair.Value.RequestedAt < snapshotStarted
                && (!string.IsNullOrWhiteSpace(pair.Value.ReservationId) || pair.Value.RequestedAt.AddMinutes(5) < snapshotStarted)
                && !reservations.Where(IsExistingReservation).Any(pair.Value.Matches)
                && !facts.Any(pair.Value.Matches)).ToArray();
        }
        // Recheck that the original receipt is still the one selected, and avoid competing with a live Add.
        foreach (var pair in obsolete)
        {
            lock (Gate)
                if (!RecoveryOrigins.TryGetValue(pair.Key, out var latest) || latest != pair.Value) continue;
            try { RemoveRecoveryOrigin(context, pair.Key); }
            catch (Exception ex) { ReportFailure(context, "recoveryOriginPrune", ex); }
        }
    }

    internal static bool IsCurrentReservationEvidence(AIrhythmRuntimeSnapshot snapshot)
    {
        lock (Gate) return snapshot.ReservationEvidenceGeneration >= 0
            && snapshot.ReservationEvidenceGeneration == _cacheGeneration && _recordingFactsLoaded
            && RecordingFactsDirtyMonths.Count == 0;
    }
}
