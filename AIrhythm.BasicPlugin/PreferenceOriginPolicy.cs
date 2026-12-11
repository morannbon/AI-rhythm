namespace AIrhythm.BasicPlugin;

// All preference aggregates use verified original reservation intent/source.
// Recovery operations preserve recording facts but do not represent another user preference.
internal sealed record AIrhythmRecoveryReservationOrigin(
    AIrhythmEventIdentity Event, DateTimeOffset RequestedAt, string ReservationId = "")
{
    internal bool Matches(TvAirReservationDto reservation)
    {
        if (reservation.NetworkId != Event.NetworkId || reservation.TransportStreamId != Event.TransportStreamId
            || reservation.ServiceId != Event.ServiceId)
            return false;
        var exactSlot = reservation.EventNumber == Event.EventNumber
            && (reservation.ScheduledStart ?? reservation.Start) == Event.Start;
        var ownedRequest = string.Equals(reservation.CreatedByPluginId, AIrhythmIdentity.PluginId, StringComparison.OrdinalIgnoreCase)
            && reservation.CreatedAt >= RequestedAt.AddSeconds(-2)
            && reservation.CreatedAt <= RequestedAt.AddMinutes(5);
        return ReservationId.Length > 0
            ? string.Equals(ReservationId, reservation.ReservationId, StringComparison.OrdinalIgnoreCase)
                && (exactSlot || ownedRequest)
            : exactSlot && ownedRequest;
    }

    internal bool Matches(TvAirRecordingHistoryDto recording)
        => ReservationId.Length > 0
            && string.Equals(ReservationId, recording.ReservationId, StringComparison.OrdinalIgnoreCase)
            && recording.NetworkId == Event.NetworkId && recording.TransportStreamId == Event.TransportStreamId
            && recording.ServiceId == Event.ServiceId && recording.EventId == Event.EventNumber
            && (recording.ScheduledStartTime == default ? recording.Start : recording.ScheduledStartTime) == Event.Start;
}
internal static class AIrhythmPreferenceOriginPolicy
{
    internal const double IncidentalContributorWeight = 0.25d;
    internal const string RecoverySource = "AIrhythmRecovery";

    internal static bool IsRecoverySource(string? source)
        => string.Equals(source, RecoverySource, StringComparison.OrdinalIgnoreCase);

    internal static string RecordingSource(TvAirRecordingHistoryDto recording, TvAirReservationDto? origin)
        => AIrhythmDataState.IsRecoveryReservation(recording)
            || (origin is not null && AIrhythmDataState.IsRecoveryReservation(origin))
            ? RecoverySource : origin?.Source ?? string.Empty;

    internal static bool IsProgramTimeSlot(TvAirReservationIntent intent, string? source)
        => intent == TvAirReservationIntent.ProgramTimeSlot
            || string.Equals(source, "Program", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, "ProgramTimeSlot", StringComparison.OrdinalIgnoreCase);

    internal static bool IsExcludedReservation(TvAirReservationIntent intent, string? source)
        => intent == TvAirReservationIntent.System
            || string.Equals(source, "System", StringComparison.OrdinalIgnoreCase)
            || IsRecoverySource(source)
            || IsProgramTimeSlot(intent, source);

    internal static bool IsExcludedReservation(TvAirReservationDto reservation)
        => IsExcludedReservation(reservation.Intent, reservation.Source)
            || AIrhythmDataState.IsRecoveryReservation(reservation);

    // Unknown provenance cannot prove that the recording was not caused by a time-slot reservation.
    // All AI-rhythm projections, including factual totals, share this admission rule.
    internal static bool AllowsRecordingPreference(bool known, TvAirReservationIntent intent, string? source)
        => known && !IsExcludedReservation(intent, source)
            && (intent != TvAirReservationIntent.Unspecified || !string.IsNullOrWhiteSpace(source));

    internal static bool AllowsReservation(TvAirReservationDto reservation)
        => !IsExcludedReservation(reservation)
            && (reservation.Intent != TvAirReservationIntent.Unspecified
                || !string.IsNullOrWhiteSpace(reservation.Source));

    // A rule is one user intent. Its generated broadcasts are facts, not independent
    // user decisions. The rule's weak evidence is divided across its reservations.
    internal const double AutomatedRuleIntentWeight = 0.25d;

    internal static bool IsAutomatedReservation(TvAirReservationDto reservation)
        => reservation.Intent is TvAirReservationIntent.AutomaticSearch or TvAirReservationIntent.KeywordRule;

    internal static string AutomatedEvidenceCohort(TvAirReservationDto reservation)
    {
        if (!IsAutomatedReservation(reservation)) return string.Empty;
        if (reservation.SourceRuleId is int ruleId && ruleId > 0)
            return $"rule:{(int)reservation.Intent}:{ruleId}";
        // Missing rule provenance must never make every generated airing an independent choice.
        return $"unattributed:{(int)reservation.Intent}:{(reservation.Source ?? string.Empty).Trim().ToUpperInvariant()}";
    }

    internal static IReadOnlyDictionary<string, double> ReservationEvidenceScales(
        IReadOnlyList<TvAirReservationDto> reservations)
    {
        var eligible = reservations.Where(AllowsReservation)
            .Where(x => !string.IsNullOrWhiteSpace(x.ReservationId))
            .GroupBy(x => x.ReservationId, StringComparer.Ordinal)
            .Select(x => x.First()).ToArray();
        var counts = eligible.Where(IsAutomatedReservation)
            .GroupBy(AutomatedEvidenceCohort, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Select(AIrhythmDataState.ReservationEvidenceCausalIdentity)
                .Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);
        return eligible.ToDictionary(x => x.ReservationId,
            x => IsAutomatedReservation(x)
                ? AutomatedRuleIntentWeight / counts[AutomatedEvidenceCohort(x)]
                : 1.0d,
            StringComparer.Ordinal);
    }
}
