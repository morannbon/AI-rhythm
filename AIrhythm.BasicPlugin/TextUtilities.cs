namespace AIrhythm.BasicPlugin;

internal static class AIrhythmText
{
    internal static bool ContainsAny(string value, params string[] words)
        => words.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));

    // One role-vocabulary authority for broadcast metadata and saved contributor evaluation.
    internal static readonly IReadOnlyDictionary<string, string> ContributorRoleMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["出演"] = "cast", ["出演者"] = "cast", ["キャスト"] = "cast", ["主演"] = "cast",
        ["声の出演"] = "voice", ["声優"] = "voice", ["ナレーター"] = "voice", ["ナレーション"] = "voice", ["語り"] = "voice",
        ["司会"] = "host", ["mc"] = "host", ["ＭＣ"] = "host", ["キャスター"] = "host", ["気象キャスター"] = "host", ["局長"] = "host", ["局員"] = "cast", ["ゲスト"] = "guest", ["講師"] = "guest", ["達人"] = "guest",
        ["解説"] = "commentator", ["実況"] = "commentator", ["コメンテーター"] = "commentator",
        ["原作"] = "author", ["原作者"] = "author",
        ["監督"] = "director", ["脚本"] = "writer", ["演出"] = "director",
        ["プロデューサー"] = "producer", ["制作"] = "production", ["製作"] = "production",
        ["音楽"] = "music", ["アーティスト"] = "artist", ["歌"] = "artist"
    };
    private static readonly HashSet<string> ContributorLabelTokens = new(
        ContributorRoleMap.Keys.Concat(new[] { "スケーター", "選手", "アナウンサー", "最高顧問", "顧問", "コーチ", "ほか", "他", "ほか多数", "その他" })
            .Select(label => label.Normalize(NormalizationForm.FormKC).ToLowerInvariant()),
        StringComparer.OrdinalIgnoreCase);

    internal static bool IsKnownContributorLabel(string normalizedIdentity)
        => ContributorLabelTokens.Contains(normalizedIdentity);

    // Broadcast credits may repeat their role or attach a character name to an actor with an
    // explicit Cast separator. Normalize width and verify the declared role before extracting
    // a person. The result is shared by new EPG credits and the scoring projection; legacy
    // compact keys are never reverse-split or rewritten.
    private static readonly Regex ContributorCharacterCastCreditRegex = new(
        @"^(?<character>[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\u30A1-\u30FA\u30FC-\u30FF・\p{Nd}]{1,48})Cast(?<performer>[^【】\r\n]{2,80})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A capitalized ensemble/agency credit preceding one complete Japanese name is
    // affiliation, not a second person. Do not apply this to unlabelled prose, mixed
    // people, or tracked SearchCast search expressions.
    private static readonly Regex ContributorAffiliatedPersonRegex = new(
        @"^[A-Z]{3,16}[ ]+(?<person>[\p{IsCJKUnifiedIdeographs}]{2,6})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorAttachedDirectorTitleRegex = new(
        @"^(?<person>[\p{IsCJKUnifiedIdeographs}]{3,6})監督$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsExplicitLatinFullName(string value)
        => value.Contains(' ') && FixedRegex.IsMatch(value,
            @"^[A-Za-z][A-Za-z'’.-]*(?:[ ]+[A-Za-z][A-Za-z'’.-]*){1,3}$",
            RegexOptions.CultureInvariant);

    // One anchored spelling grammar is used by source-level explicit-role checks and
    // the saved scoring evidence gate. It is not a rule for any named performer.
    private static bool IsStylizedJapaneseContributorName(string value)
        => FixedRegex.IsMatch(value,
            @"^[\p{IsCJKUnifiedIdeographs}]{2,4}[A-Za-z][\p{IsCJKUnifiedIdeographs}]$",
            RegexOptions.CultureInvariant);

    // An explicit Cast marker establishes the direction of the relationship, but not that
    // the remaining text is one person. Avoid guessing splits across Japanese surnames or
    // repeated credits. Accepted shapes are undelimited names, a two-part katakana name,
    // a delimited initial, or a regular Latin full name.
    private static bool IsSingleExplicitCastPerformer(string performer)
        => FixedRegex.IsMatch(performer,
                @"^[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\u30A1-\u30FA\u30FC-\u30FF]{2,20}$",
                RegexOptions.CultureInvariant)
            || FixedRegex.IsMatch(performer,
                @"^[\u30A1-\u30FA\u30FC-\u30FF]{1,20}・[\u30A1-\u30FA\u30FC-\u30FF]{2,30}$",
                RegexOptions.CultureInvariant)
            || CanonicalDelimitedMiddleInitial(performer) is not null
            || IsStylizedJapaneseContributorName(performer)
            || IsExplicitLatinFullName(performer);

    // A field can contain a more precise role than its enclosing EPG heading.
    // Only an explicit role marker and a complete single-person shape can override
    // that heading. Programme banners and quoted song titles are never identities.
    private static readonly Regex ContributorExplicitPresenterCreditRegex = new(
        @"^(?:【\s*(?<heading>[^【】\r\n]{1,60})\s*】\s*)?■\s*(?<label>[\p{L}]{1,20})[\s：:]+(?<person>[^【】\r\n]{2,80})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorExplicitSongCreditRegex = new(
        @"^(?:主題歌|挿入歌|オープニングテーマ|エンディングテーマ|テーマ曲|劇伴)\s*[:：]\s*(?<person>[^「」【】\r\n]{2,80}?)\s*「[^「」【】\r\n]{1,80}」(?:\s*\((?<note>[^()「」\r\n]{2,80})\))?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorAngleRoleCreditRegex = new(
        @"^<\s*(?<label>[\p{L}]{1,20})\s*>\s*(?<person>[^<>\r\n]{2,160})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorColonPerformerCreditRegex = new(
        @"^(?<character>[^:：\r\n【】「」]{1,64})\s*[:：]\s*(?<person>[^:：\r\n【】「」]{2,80})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorBracketRoleCreditRegex = new(
        @"^【\s*(?<label>[^【】\r\n]{1,24})\s*】\s*(?<person>[^【】\r\n]{2,100})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Bracketed headers and colon-headed broadcast roles share one bounded grammar.
    // A declared appearance title (such as 局長/局員) is a role ONLY when the
    // broadcaster provides an explicit header. It cannot establish a person by itself.
    // A plain header needs a real token boundary; never discover "司会" inside
    // programme prose such as "総合司会". The role authority is the map above.
    private static readonly Regex ContributorRoleSectionRegex = new(
        $@"【\s*(?<bracketLabel>[^【】\r\n]{{1,24}})\s*】|(?<![\p{{L}}\p{{Nd}}])(?<plainLabel>{string.Join("|", ContributorRoleMap.Keys.OrderByDescending(x => x.Length).Select(Regex.Escape))})\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorUnbracketedRoleCreditRegex = new(
        $@"^(?<label>{string.Join("|", ContributorRoleMap.Keys.OrderByDescending(x => x.Length).Select(Regex.Escape))})\s+(?<person>[^【】\r\n]{{2,80}})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorJapaneseSpacedNameRegex = new(
        @"^[\p{IsCJKUnifiedIdeographs}]{1,4} [\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{1,6}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorGenerationalStageNameRegex = new(
        @"^[一二三四五六七八九十百0-9]{1,3}代目[\p{IsCJKUnifiedIdeographs}]{2,7}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorCharacterReadingCreditRegex = new(
        @"^[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}・]{2,32}\([\p{IsHiragana}\p{IsKatakana}・ー]{2,45}\)\s*[:：]\s*(?<person>[^:：\r\n]{2,80})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorEllipsisCreditRegex = new(
        @"^(?:【\s*(?<label>[^【】\r\n]{1,24})\s*】\s*)?(?<descriptor>[^…【】\r\n]{2,64})(?:…|\.{3})(?<person>[^…【】\r\n]{2,64})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorPresenterMemberNoteRegex = new(
        @"^(?<person>[^()（）\r\n]{2,40})\s*\((?<affiliation>[^()（）\r\n]{2,40}アナウンサー)\)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ContributorSongHeadingRegex = new(
        @"^(?:主題歌|挿入歌|オープニングテーマ|エンディングテーマ|テーマ曲|劇伴)\s*[:：]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Explicit source labels can refine a broad cast heading, but cannot turn
    // unrelated staff credits into a person's appearance. All consumers share this
    // role check rather than adding another role vocabulary or title-specific cases.
    private static bool IsAppearanceContributorRole(string role)
        => role is "cast" or "host" or "guest" or "commentator" or "voice";

    private static bool TryResolveContributorRole(string enclosingRole, string label, out string creditedRole)
    {
        creditedRole = enclosingRole;
        if (!ContributorRoleMap.TryGetValue(label.Trim(), out var declaredRole)
            || (declaredRole != enclosingRole
                && !(IsAppearanceContributorRole(enclosingRole) && IsAppearanceContributorRole(declaredRole))))
            return false;
        creditedRole = declaredRole;
        return true;
    }

    private static bool IsExplicitOneWordStageName(string value)
        => FixedRegex.IsMatch(value, @"^[A-Z][a-z]{2,31}$", RegexOptions.CultureInvariant);

    // A member's parenthetical station affiliation is descriptive metadata, not
    // another person's name. Require a complete announcer-office label and never
    // discard arbitrary parentheses or quoted names from the source.
    private static string? ExplicitPresenterMember(string source, bool allowJapaneseNameSpace = false)
    {
        var candidate = source.Trim();
        // An explicit narration role may carry a separated Japanese surname/given
        // name. Other credited roles retain the historical multi-chunk protection.
        if (allowJapaneseNameSpace && ContributorJapaneseSpacedNameRegex.IsMatch(candidate))
            candidate = candidate.Replace(" ", string.Empty, StringComparison.Ordinal);
        var affiliated = ContributorAffiliatedPersonRegex.Match(candidate);
        if (affiliated.Success) candidate = affiliated.Groups["person"].Value;
        var note = ContributorPresenterMemberNoteRegex.Match(candidate);
        if (note.Success) candidate = note.Groups["person"].Value.Trim();
        else if (candidate.Contains('(') || candidate.Contains(')'))
        {
            // A trailing affiliation is metadata, not a second performer. Accept it
            // only behind a proven role label and only when it cannot itself name
            // another person. An ordinary second Japanese/Latin name is never erased.
            var trailing = FixedRegex.Match(candidate,
                @"^(?<person>[^()（）\r\n]{2,40})\s*\((?<note>[^()（）\r\n]{2,40})\)$",
                RegexOptions.CultureInvariant);
            if (!trailing.Success) return null;
            var annotation = trailing.Groups["note"].Value.Trim();
            if (!FixedRegex.IsMatch(annotation, @"[A-Za-z]", RegexOptions.CultureInvariant)
                || FixedRegex.IsMatch(annotation, @"[,，、/／:：■【】「」]", RegexOptions.CultureInvariant)
                || IsSingleExplicitCastPerformer(annotation)
                || IsExplicitLatinFullName(annotation)
                || IsExplicitOneWordStageName(annotation)) return null;
            candidate = trailing.Groups["person"].Value.Trim();
        }
        return IsSingleExplicitCastPerformer(candidate) && !IsKnownContributorLabel(candidate)
            ? candidate : null;
    }

    // Returns true for a recognizable structure even when its evidence is invalid.
    // A null person means defer the entire input instead of compacting it into an
    // apparently valid saved identity. Parse explicit role and person boundaries
    // before generic mixed-script and whitespace tests.
    internal static bool TryResolveExplicitContributorCredit(
        string enclosingRole, string? source, out string creditedRole, out string? person)
    {
        creditedRole = enclosingRole;
        person = null;
        if (string.IsNullOrWhiteSpace(source)) return false;
        var value = source.Normalize(NormalizationForm.FormKC).Trim();

        if (ContributorSongHeadingRegex.IsMatch(value))
        {
            if (enclosingRole is not ("music" or "artist")) return true;
            var song = ContributorExplicitSongCreditRegex.Match(value);
            if (!song.Success) return true;
            var note = song.Groups["note"];
            // A second credited artist after the song title is not publisher metadata.
            if (note.Success && !FixedRegex.IsMatch(note.Value,
                    @"(?:レーベル|レコード|発売元|販売元|音楽出版社|配信元|著作権)",
                    RegexOptions.CultureInvariant)) return true;
            var candidate = song.Groups["person"].Value.Trim();
            if (!IsSingleExplicitCastPerformer(candidate) && !IsExplicitOneWordStageName(candidate))
                return true;
            creditedRole = "artist";
            person = candidate;
            return true;
        }

        if (value.Contains('■'))
        {
            var presenter = ContributorExplicitPresenterCreditRegex.Match(value);
            if (!presenter.Success || !TryResolveContributorRole(enclosingRole,
                    presenter.Groups["label"].Value, out creditedRole)) return true;
            var heading = presenter.Groups["heading"].Value.Trim();
            if (ContributorRoleMap.TryGetValue(heading, out var headingRole)
                && headingRole != enclosingRole && headingRole != creditedRole) return true;
            person = ExplicitPresenterMember(presenter.Groups["person"].Value);
            return true;
        }

        var angled = ContributorAngleRoleCreditRegex.Match(value);
        if (angled.Success)
        {
            if (!TryResolveContributorRole(enclosingRole, angled.Groups["label"].Value, out creditedRole))
                return true;
            person = ExplicitPresenterMember(angled.Groups["person"].Value,
                allowJapaneseNameSpace: creditedRole == "voice");
            return true;
        }

        // A reading in parentheses confirms that the left hand side names a
        // character. The right hand side must still pass the single-performer gate;
        // a one-word Latin stage name is allowed only under this explicit structure.
        if (enclosingRole is "cast" or "voice")
        {
            var reading = ContributorCharacterReadingCreditRegex.Match(value);
            if (reading.Success)
            {
                var performer = reading.Groups["person"].Value.Trim();
                if (IsSingleExplicitCastPerformer(performer) || IsExplicitOneWordStageName(performer))
                    person = performer;
                return true;
            }
        }

        // A colon between a character or an explicitly named role and its performer
        // establishes the RIGHT side as the person. The character may contain mixed
        // scripts and middle dots; only the bounded performer must prove one identity.
        if ((enclosingRole is "cast" or "voice") && (value.Contains(':') || value.Contains('：')))
        {
            var colon = ContributorColonPerformerCreditRegex.Match(value);
            if (colon.Success)
            {
                var character = colon.Groups["character"].Value.Trim();
                var candidate = colon.Groups["person"].Value.Trim();
                if (ContributorRoleMap.ContainsKey(character))
                {
                    if (!TryResolveContributorRole(enclosingRole, character, out creditedRole)) return true;
                }
                else if (character.Length == 0 || IsKnownContributorLabel(character)) return true;
                if (ExplicitPresenterMember(candidate) is { } actor)
                    person = actor;
            }
            return true;
        }

        // An ellipsis is a declared character/occupation-to-performer boundary.
        // Require a complete right-hand person and a compatible broadcast role;
        // unmarked prose or multi-person bodies are never split by inference.
        if (value.Contains('…') || value.Contains("...", StringComparison.Ordinal))
        {
            var credit = ContributorEllipsisCreditRegex.Match(value);
            if (!credit.Success) return true;
            var label = credit.Groups["label"];
            if (label.Success)
            {
                if (!TryResolveContributorRole(enclosingRole, label.Value, out creditedRole))
                    return true;
            }
            else if (enclosingRole is not ("cast" or "voice")) return true;
            var performer = credit.Groups["person"].Value.Trim();
            if (!IsSingleExplicitCastPerformer(performer)
                || IsKnownContributorLabel(performer)
                || !FixedRegex.IsMatch(performer,
                    @"^[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{2,8}$",
                    RegexOptions.CultureInvariant)) return true;
            // Without a heading the descriptor must be a short Japanese character name.
            if (!label.Success && !FixedRegex.IsMatch(credit.Groups["descriptor"].Value.Trim(),
                    @"^[\p{IsCJKUnifiedIdeographs}]{2,16}$", RegexOptions.CultureInvariant))
                return true;
            person = performer;
            return true;
        }
        var bracket = ContributorBracketRoleCreditRegex.Match(value);
        if (bracket.Success)
        {
            // Unrecognized brackets may be character names, not credit roles.
            // Keep the existing character-labelled performer route intact.
            if (!ContributorRoleMap.ContainsKey(bracket.Groups["label"].Value.Trim())) return false;
            if (!TryResolveContributorRole(enclosingRole, bracket.Groups["label"].Value, out creditedRole))
                return true;
            person = ExplicitPresenterMember(bracket.Groups["person"].Value,
                allowJapaneseNameSpace: creditedRole == "voice");
            return true;
        }
        var unbracketed = ContributorUnbracketedRoleCreditRegex.Match(value);
        if (unbracketed.Success)
        {
            if (!TryResolveContributorRole(enclosingRole, unbracketed.Groups["label"].Value, out creditedRole))
                return true;
            person = ExplicitPresenterMember(unbracketed.Groups["person"].Value,
                allowJapaneseNameSpace: creditedRole == "voice");
            return true;
        }
        return false;
    }

    // Broadcast contributor fields can carry a chain of bracketed or colon-headed
    // roles: "【出演】A、B【語り】C", "MC：A 解説：B", or an unheaded first
    // section followed by "ゲスト：C". Only explicit markers create boundaries.
    // One role dictionary authorizes both spellings. Each confirmed member still
    // passes through the single metadata/scoring admission gate in the caller.
    // An unknown bracket header or incompatible staff role invalidates the field.
    internal static bool TryResolveExplicitContributorRoleSections(
        string enclosingRole, string? source,
        out IReadOnlyList<(string Role, string Person)> people)
    {
        people = Array.Empty<(string Role, string Person)>();
        if (string.IsNullOrWhiteSpace(source)) return false;
        var value = source.Normalize(NormalizationForm.FormKC).Trim();
        var sections = ContributorRoleSectionRegex.Matches(value);
        if (sections.Count == 0 || sections.Count > 12) return false;
        var first = sections[0];
        if (value.StartsWith('【') && first.Index != 0) return false;
        // The legacy cast-character grammar owns unknown first brackets.
        if (first.Index == 0 && first.Groups["bracketLabel"].Success
            && !ContributorRoleMap.ContainsKey(first.Groups["bracketLabel"].Value.Trim()))
            return false;

        var parts = new List<(string Role, string Label, string Body)>(sections.Count + 1);
        if (first.Index > 0)
        {
            if (value[..first.Index].IndexOf('【') >= 0 || value[..first.Index].IndexOf('】') >= 0)
                return true;
            parts.Add((enclosingRole, string.Empty, value[..first.Index]));
        }

        // Validate ALL headings before admitting even one person. A role mismatch
        // must not leave a partially accepted field behind.
        for (var i = 0; i < sections.Count; i++)
        {
            var header = sections[i];
            var label = header.Groups["bracketLabel"].Success
                ? header.Groups["bracketLabel"].Value.Trim()
                : header.Groups["plainLabel"].Value.Trim();
            if (!TryResolveContributorRole(enclosingRole, label, out var sectionRole))
                return true;
            var end = i + 1 < sections.Count ? sections[i + 1].Index : value.Length;
            var body = value[(header.Index + header.Length)..end];
            if (body.IndexOf('【') >= 0 || body.IndexOf('】') >= 0)
                return true; // an unknown or incomplete bracket cannot be guessed
            parts.Add((sectionRole, label, body));
        }

        var confirmed = new List<(string Role, string Person)>(8);
        for (var index = 0; index < parts.Count; index++)
        {
            var (sectionRole, label, originalBody) = parts[index];
            var body = originalBody.Trim();
            var hasNextSection = index + 1 < parts.Count;
            if (hasNextSection)
                body = body.TrimEnd(',', '、', '，', '/', '／', '＆', '&', ' ', '　');
            if (body.Length == 0 || (!hasNextSection && ",、，/／＆&".Contains(body[^1])))
                return true;
            // Quoted song titles can themselves contain punctuation. Preserve the
            // complete music attribution or defer the incomplete source.
            if (body.Contains('「') || body.Contains('」'))
            {
                if (sectionRole is not ("music" or "artist")
                    || !TryResolveExplicitContributorCredit(sectionRole, body,
                        out var songRole, out var artist) || artist is null)
                    continue;
                confirmed.Add((songRole, artist));
                continue;
            }
            var entries = FixedRegex.Split(body, @"\s*(?:、|,|，|/|／|＆|&)\s*", RegexOptions.CultureInvariant);
            if (entries.Length > 16 || entries.Any(string.IsNullOrWhiteSpace))
                return true;
            foreach (var entry in entries)
            {
                var cleaned = entry.Trim();
                // A character:performer or occupation…performer boundary is
                // resolved under the already proven source role. Other members
                // are presented to the very same explicit-role single-name gate.
                // An unheaded leading section inherits the enclosing role;
                // it cannot assert a different role or silently strip arbitrary
                // text. Only already bounded character:performer structures may
                // use the explicit credit parser without a heading.
                if (label.Length == 0)
                {
                    if (IsAppearanceContributorRole(sectionRole)
                        && (cleaned.Contains(':') || cleaned.Contains('：'))
                        && TryResolveExplicitContributorCredit(sectionRole, cleaned,
                            out var inferredRole, out var inferredPerson)
                        && inferredPerson is not null && inferredRole == sectionRole)
                        confirmed.Add((inferredRole, inferredPerson));
                    else if (ExplicitPresenterMember(cleaned,
                                 allowJapaneseNameSpace: sectionRole == "voice") is { } direct)
                        confirmed.Add((sectionRole, direct));
                    if (confirmed.Count >= 24) break;
                    continue;
                }
                var creditSource = IsAppearanceContributorRole(sectionRole)
                    && (cleaned.Contains(':') || cleaned.Contains('：'))
                    ? cleaned : $"【{label}】{cleaned}";
                if (!TryResolveExplicitContributorCredit(sectionRole, creditSource,
                        out var resolvedRole, out var person) || person is null)
                    continue;
                confirmed.Add((resolvedRole, person));
                if (confirmed.Count >= 24) break;
            }
        }
        people = confirmed;
        return true;
    }

    // A group header must prove the role before anything is split. Plain middle
    // dots are not multi-person evidence, but a role-marked list of complete
    // Japanese presenter names is. All members still pass the normal key gate.
    internal static bool TryResolveExplicitContributorGroup(
        string enclosingRole, string? source, out string creditedRole, out string? members)
    {
        creditedRole = enclosingRole;
        members = null;
        if (string.IsNullOrWhiteSpace(source)) return false;
        var value = source.Normalize(NormalizationForm.FormKC).Trim();
        var angled = ContributorAngleRoleCreditRegex.Match(value);
        if (angled.Success)
        {
            if (!TryResolveContributorRole(enclosingRole, angled.Groups["label"].Value, out creditedRole))
                return true;
            var body = angled.Groups["person"].Value.Trim();
            // Do not mistake one transliterated stage name or dotted initials for a list.
            if (ExplicitPresenterMember(body, allowJapaneseNameSpace: creditedRole == "voice") is not null) return false;
            if (!body.Contains('・') && body.IndexOfAny(new[] { '、', ',', '＆', '&' }) < 0)
                return false;
            var entries = FixedRegex.Split(body, @"\s*(?:・|、|,|＆|&)\s*", RegexOptions.CultureInvariant);
            if (entries.Length < 2 || entries.Length > 8) return true;
            var people = new List<string>(entries.Length);
            foreach (var entry in entries)
            {
                var candidate = ExplicitPresenterMember(entry);
                // An unlabelled katakana name with a middle dot is not a proven list.
                if (candidate is null) return true;
                people.Add(candidate);
            }
            members = string.Join("、", people);
            return true;
        }

        if (!value.Contains('■')) return false;
        var marked = ContributorExplicitPresenterCreditRegex.Match(value);
        if (!marked.Success) return false;
        var bodyMarked = marked.Groups["person"].Value.Trim();
        if (bodyMarked.IndexOfAny(new[] { '、', ',', '＆', '&' }) < 0) return false;
        if (bodyMarked.Contains('「') || bodyMarked.Contains('」')) return true;
        var markedEntries = FixedRegex.Split(bodyMarked, @"\s*(?:、|,|＆|&)\s*", RegexOptions.CultureInvariant);
        if (markedEntries.Length < 2 || markedEntries.Length > 8 || markedEntries.Any(x => string.IsNullOrWhiteSpace(x)))
            return true;
        var firstOnly = value[..marked.Groups["person"].Index] + markedEntries[0];
        if (!TryResolveExplicitContributorCredit(enclosingRole, firstOnly, out var validatedRole, out var firstPerson)
            || firstPerson is null)
            return true;
        creditedRole = validatedRole;
        members = bodyMarked;
        return true;
    }

    internal static string? NormalizeContributorCreditSource(string role, string? source)
    {
        var value = (source ?? string.Empty).Normalize(NormalizationForm.FormKC).Trim();
        if (value.StartsWith('【'))
        {
            var labelled = FixedRegex.Match(value,
                @"^【\s*(?<label>[^【】\r\n]{1,40})\s*】\s*(?<person>[^【】\r\n]{2,80})$",
                RegexOptions.CultureInvariant);
            if (labelled.Success)
            {
                var label = labelled.Groups["label"].Value.Trim();
                if (ContributorRoleMap.TryGetValue(label, out var labelledRole))
                {
                    if (labelledRole != role) return null;
                    value = labelled.Groups["person"].Value.Trim();
                }
                else if (role is "cast" or "voice")
                {
                    // Character labels in cast/voice fields are not a second person.
                    value = labelled.Groups["person"].Value.Trim();
                }
            }
        }

        if ((role is "cast" or "voice") && value.Contains("Cast", StringComparison.OrdinalIgnoreCase))
        {
            var characterCredit = ContributorCharacterCastCreditRegex.Match(value);
            if (characterCredit.Success)
            {
                var character = characterCredit.Groups["character"].Value;
                if (!IsKnownContributorLabel(character.ToLowerInvariant())
                    && character[0] != '・' && character[^1] != '・')
                {
                    var performer = characterCredit.Groups["performer"].Value.Trim();
                    if (IsSingleExplicitCastPerformer(performer))
                        return performer;
                }
            }
        }
        // An attached occupational title is not part of a person's name. Require a
        // complete three-or-more-kanji personal-name shape before removing "監督";
        // standalone offices such as "最高顧問" are never split into a fake person.
        if (role is "cast" or "director" or "host" or "guest" or "commentator")
        {
            var titled = ContributorAttachedDirectorTitleRegex.Match(value);
            if (titled.Success)
                return titled.Groups["person"].Value;
        }
        if (role is "cast" or "voice" or "artist" or "host" or "guest")
        {
            var affiliated = ContributorAffiliatedPersonRegex.Match(value);
            if (affiliated.Success)
                return affiliated.Groups["person"].Value;
        }
        return value;
    }

    // Explicit dot-separated initials are evidence of ONE transliterated name, not mixed credits.
    // The source separators must survive in the identity: an old compact key cannot prove them.
    // A katakana given name plus an initial, or two/three Latin initials plus a katakana surname,
    // is accepted only as a complete anchored form. The katakana range excludes the middle dot.
    internal static string? CanonicalDelimitedMiddleInitial(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var normalized = source.Normalize(NormalizationForm.FormKC).Trim();
        // Three or four explicitly separated initials can themselves be a complete
        // stage name. Two initials without a surname are still not sufficient.
        if (FixedRegex.IsMatch(normalized, @"^[A-Za-z](?:\s*・\s*[A-Za-z]){2,3}$",
                RegexOptions.CultureInvariant))
            return string.Join("・", normalized.Split('・').Select(part => part.Trim().ToLowerInvariant()));
        if (!FixedRegex.IsMatch(normalized,
                @"^(?:(?:[\u30A1-\u30FA\u30FC-\u30FF]{2,}\s*・\s*[A-Za-z])|(?:[A-Za-z]\s*・\s*[A-Za-z](?:\s*・\s*[A-Za-z])?))\s*・\s*[\u30A1-\u30FA\u30FC-\u30FF]{2,}$",
                RegexOptions.CultureInvariant))
            return null;
        return string.Join("・", normalized.Split('・').Select(part => part.Trim().ToLowerInvariant()));
    }

    // A credit must identify one entity, not a programme role or an opaque concatenation. This gate is
    // shared by current metadata extraction and the reversible scoring projection for saved credits.
    // SearchCast intent is explicitly exempted at its own caller; no saved observation is deleted.
    internal static bool IsUnsupportedContributorIdentity(string entity, string role)
    {
        if (string.IsNullOrWhiteSpace(entity)) return true;
        if (IsKnownContributorLabel(entity)) return true;
        // Saved compact identities cannot prove that a trailing title was part
        // of the contributor's actual name. Quarantine at scoring time without
        // rewriting any historical observation or user-authored SearchCast rule.
        if (FixedRegex.IsMatch(entity,
                @"^(?:(?:最高|名誉|特別|総|副)?(?:顧問|監督|コーチ)|[\p{IsCJKUnifiedIdeographs}]{2,12}(?:監督|顧問|コーチ))$",
                RegexOptions.CultureInvariant))
            return true;
        if (HasAmbiguousContributorBoundary(entity)) return true;
        // A role plus an unseparated programme qualifier is not a person. Roles ending
        // in a presenter/broadcast occupation remain labels even with a changing prefix.
        // This is one structural rule for new credits and persisted scoring evidence.
        if (FixedRegex.IsMatch(entity,
                @"^[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{0,20}(?:キャスター|アナウンサー|ナレーター|司会者|解説者|実況者|リポーター|レポーター)$",
                RegexOptions.CultureInvariant))
            return true;
        // Theme-song and music-credit headings describe what is being credited,
        // not the creator's identity. Preserve the original credit for later analysis.
        if ((role is "music" or "artist")
            && FixedRegex.IsMatch(entity,
                @"^[\p{L}\p{N}]{0,64}(?:テーマソング|テーマ曲|主題歌|挿入歌|劇伴|オープニングテーマ|エンディングテーマ)$",
                RegexOptions.CultureInvariant))
            return true;
        // With no surviving person separator a long all-kanji credit cannot prove
        // one identity. Do not guess constituent names from character counts.
        if (FixedRegex.IsMatch(entity, @"^[\p{IsCJKUnifiedIdeographs}]{7,}$", RegexOptions.CultureInvariant)
            && !ContributorGenerationalStageNameRegex.IsMatch(entity))
            return true;
        // A broadcast location, studio or live relay label is context, not an identifiable contributor.
        // Apply to both current metadata and the scoring-only projection of saved observations.
        if (FixedRegex.IsMatch(entity,
                @"^(?:現地|中継|会場|スタジオ|[\p{L}\p{N}]{2,}(?:現地|現地中継|会場中継|中継会場|スタジオ中継))$",
                RegexOptions.CultureInvariant))
            return true;
        if (FixedRegex.IsMatch(entity,
                @"^(?:(?:スタジオ|特別|スペシャル|番組|今週の|本日の)?(?:ゲスト|出演者|キャスト|司会|mc|解説|実況|キャスター))$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || FixedRegex.IsMatch(entity,
                @"^(?:(?:気象|ニュース|スポーツ)?キャスター)[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{2,}$",
                RegexOptions.CultureInvariant))
            return true;
        // "主題歌 + song/artist" without a delimiter cannot establish a person or artist identity.
        // Do not guess a split from a role prefix; retain the original evidence for later re-evaluation.
        if (FixedRegex.IsMatch(entity, @"^(?:主題歌|挿入歌|劇伴|テーマ曲|エンディングテーマ|オープニングテーマ)[\p{L}\p{N}]+$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;
        return false;
    }

    // A long katakana character label fused with a kanji performer, or multiple
    // unseparated script families, cannot establish a single contributor identity.
    internal static bool HasAmbiguousContributorBoundary(string entity)
    {
        if (string.IsNullOrWhiteSpace(entity)) return false;
        if (CanonicalDelimitedMiddleInitial(entity) is not null) return false;
        // A Japanese stage name can deliberately place ONE Latin letter between
        // a kanji surname and a one-kanji given-name ending (e.g. surname+B+字).
        // Two-kanji suffixes remain ambiguous: never accept arbitrary fused names.
        if (IsStylizedJapaneseContributorName(entity)) return false;
        // A Latin initial accompanied by an unverified middle-dot structure is not
        // evidence of one complete name. Defer it rather than silently compacting dots.
        if (entity.Contains('・') && FixedRegex.IsMatch(entity, @"[A-Za-z]", RegexOptions.CultureInvariant))
            return true;
        return FixedRegex.IsMatch(entity,
                @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}][A-Za-z][A-Za-z.'-]*[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]",
                RegexOptions.CultureInvariant)
            || FixedRegex.IsMatch(entity,
                @"^[\p{IsKatakana}]{5,}[\p{IsCJKUnifiedIdeographs}]{3,}$",
                RegexOptions.CultureInvariant);
    }

}

// Bounded exact-input memoization for immutable title-only transformations.
// Computation runs outside the lock; no cache lock is held during nested parsing.
internal sealed class AIrhythmTitleTransformCache<TKey, TValue> where TKey : notnull
{
    private const int EntryLimit = 50000;
    private const int CharacterLimit = 4000000;
    private const int MaxInputLength = 4096;
    private readonly object _gate = new();
    private readonly Dictionary<TKey, (TValue Value, LinkedListNode<TKey> Node, int Length)> _items = new();
    private readonly LinkedList<TKey> _order = new();
    private int _characters;

    internal TValue GetOrAdd(TKey key, int length, Func<TKey, TValue> compute)
    {
        if (length > MaxInputLength) return compute(key);
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var hit))
            {
                _order.Remove(hit.Node);
                _order.AddLast(hit.Node);
                return hit.Value;
            }
        }
        var value = compute(key);
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var existing)) return existing.Value;
            while (_order.First is { } oldest &&
                   (_items.Count >= EntryLimit || _characters + length > CharacterLimit))
            {
                _characters -= _items[oldest.Value].Length;
                _items.Remove(oldest.Value);
                _order.RemoveFirst();
            }
            _items.Add(key, (value, _order.AddLast(key), length));
            _characters += length;
        }
        return value;
    }
}
