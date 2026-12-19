using System.IO;
using IcarusStarlink.App.Services;
using IcarusStarlink.PakIO.Safety;

namespace IcarusStarlink.App.ViewModels;

public enum SaveCheckSeverity
{
    /// <summary>Something the game can't have made: a value out of range.</summary>
    Problem,

    /// <summary>Two parts of the save disagree; the game may show or behave oddly.</summary>
    Warning,

    /// <summary>Worth knowing, harmless.</summary>
    Note,
}

/// <param name="Area">"MKHATERS", "Account", "Bestiary", "Mounts".</param>
/// <param name="FixLabel">"Turn on Caveworm Melee"; null when there's no sure fix.</param>
public sealed record SaveCheckFinding(SaveCheckSeverity Severity, string Area, string Message, string? FixLabel = null, Action? Fix = null)
{
    public bool CanFix => Fix is not null;

    /// <summary>The character or mount a finding is about (null for the account): two with the same name are still two.</summary>
    public object? Owner { get; init; }

    /// <summary>A DLC / Supporters Edition note: in Fix all only with its switch on.</summary>
    public bool IsDlc => Area == SaveChecker.DlcArea;

    /// <summary>A note's fix Fix all may make when "Include notes" is on; false when a mod might mind (turning off a flag the game doesn't know).</summary>
    public bool SafeInFixAll { get; init; } = true;

    public string SeverityLabel => Severity switch
    {
        SaveCheckSeverity.Problem => "Problem",
        SaveCheckSeverity.Warning => "Warning",
        _ => "Note",
    };

    /// <summary>What a screen reader says for the finding (the record's own text otherwise).</summary>
    public override string ToString() => $"{SeverityLabel}: {Message}";
}

/// <summary>
/// The Saves page's save check: values the game can't have made, parts that disagree (a learned talent whose unlock
/// is off, a finished mission whose reward is off), and harmless oddities. It reads the editor's
/// current state, unsaved edits included, so a check before Save checks what Save would write.
/// DLC and Supporter Edition content is checked against the cached DLC list as notes only.
/// A fix only ever makes an ordinary edit, saved with Save like any other.
/// </summary>
public static class SaveChecker
{
    public const string DlcArea = "Owned DLC";

    public static IReadOnlyList<SaveCheckFinding> Check(SavesViewModel page, SaveGameNames names, string? slotFolder)
    {
        var findings = new List<SaveCheckFinding>();
        var rules = names.TalentRules;
        var accountFlags = ByRow(page.AccountFlags);

        // Character flags given by the account's done missions and research: Olympus' Glacier
        // Extraction mission gives every character Voxel_Meta_Resources_Visible, and it lives in the
        // profile's Talents, not the character's (otherwise a false "no learned talent gives it").
        var grantedByAccount = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var talent in page.WorkshopTalents.Where(t => t.Rank > 0))
        {
            if (rules.GetValueOrDefault(talent.RowName) is { } rule)
            {
                for (var rank = 0; rank < Math.Min(talent.Rank, rule.GrantedFlagsByRank.Count); rank++)
                {
                    grantedByAccount.UnionWith(rule.GrantedFlagsByRank[rank]);
                }
            }
        }

        // --- Characters ---
        foreach (var character in page.Characters)
        {
            var firstOfCharacter = findings.Count;
            CheckCharacter(character);
            for (var i = firstOfCharacter; i < findings.Count; i++)
            {
                findings[i] = findings[i] with { Owner = character };
            }
        }

        void CheckCharacter(SaveCharacterViewModel character)
        {
            var area = character.Name;
            if (long.TryParse(character.XpText, out var xp) && xp < 0)
            {
                findings.Add(new(SaveCheckSeverity.Problem, area, $"Negative XP ({xp:N0}).", "Set XP to 0", () => character.XpText = "0"));
            }

            var flags = ByRow(character.Flags);
            var learned = character.Talents.Where(t => t.Rank > 0).ToDictionary(t => t.RowName, StringComparer.OrdinalIgnoreCase);

            // A talent before another is reached when it's learned or free from the start; a Reroute
            // bend is reached when anything before it is. A row the game lacks is not reached.
            bool Reached(string row, HashSet<string> seen)
            {
                if (learned.ContainsKey(row))
                {
                    return true;
                }

                if (rules.GetValueOrDefault(row) is not { } before)
                {
                    return false;
                }

                if (!before.IsReroute)
                {
                    return before.IsFreeToReach;
                }

                return seen.Add(row) && (before.RequiredTalents.Count == 0 || before.RequiredTalents.Any(r => Reached(r, seen)));
            }

            // The learnable talents a row stands for: a Reroute bend stands for the talents before it.
            IEnumerable<string> BehindReroutes(string row, HashSet<string> seen) =>
                rules.GetValueOrDefault(row) is { IsReroute: true } bend
                    ? seen.Add(row) ? bend.RequiredTalents.SelectMany(r => BehindReroutes(r, seen)).ToList() : []
                    : [row];
            var grantedByLearned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var talent in learned.Values)
            {
                AddRankFinding(findings, area, talent, page.ModSources);
                if (rules.GetValueOrDefault(talent.RowName) is not { } rule)
                {
                    continue;
                }

                foreach (var (table, flagRow) in rule.RequiredFlags)
                {
                    var flag = table switch
                    {
                        "D_AccountFlags" => accountFlags.GetValueOrDefault(flagRow),
                        "D_CharacterFlags" => flags.GetValueOrDefault(flagRow),
                        _ => null, // D_DLCPackageData: never checked
                    };
                    if (flag is { IsUnlocked: false })
                    {
                        var where = table == "D_AccountFlags" ? "the account's unlock" : "the character's flag";
                        findings.Add(new(SaveCheckSeverity.Warning, area,
                            $"{talent.DisplayName} is learned, but {where} it needs ({flag.Name}) is off.",
                            $"Turn on {flag.Name}", () => flag.IsUnlocked = true));
                    }
                }

                // The game needs any one of the talents before it, not all of them.
                if (rule.RequiredTalents.Count > 0 && !rule.RequiredTalents.Any(r => Reached(r, [])))
                {
                    var before = rule.RequiredTalents.SelectMany(r => BehindReroutes(r, [])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var beforeNames = string.Join(" or ", before.Select(m => names.Talents.GetValueOrDefault(m)?.DisplayName ?? m));
                    var message = before.Count == 1
                        ? $"{talent.DisplayName} is learned without the talent before it ({beforeNames}). The game keeps it."
                        : $"{talent.DisplayName} is learned without any of the talents before it ({beforeNames}). The game keeps it.";
                    // One talent before it is enough: the first this character can learn, at one rank.
                    var learnable = before
                        .Select(r => character.Talents.FirstOrDefault(t => string.Equals(t.RowName, r, StringComparison.OrdinalIgnoreCase) && t.Rank == 0))
                        .FirstOrDefault(t => t is not null);
                    findings.Add(learnable is null
                        ? new(SaveCheckSeverity.Note, area, message)
                        : new(SaveCheckSeverity.Note, area, message, $"Learn {learnable.DisplayName} too", () => learnable.Rank = Math.Max(1, learnable.Rank)));
                }

                for (var rank = 0; rank < Math.Min(talent.Rank, rule.GrantedFlagsByRank.Count); rank++)
                {
                    foreach (var flagRow in rule.GrantedFlagsByRank[rank])
                    {
                        grantedByLearned.TryAdd(flagRow, talent.DisplayName);
                        if (flags.GetValueOrDefault(flagRow) is { IsUnlocked: false } flag)
                        {
                            findings.Add(new(SaveCheckSeverity.Warning, area,
                                $"{talent.DisplayName} is learned, but the flag it gives ({flag.Name}) is off.",
                                $"Turn on {flag.Name}", () => flag.IsUnlocked = true));
                        }
                    }
                }
            }

            foreach (var flag in character.Flags.Where(f => f.IsUnlocked && f.Kind == FlagKind.FromTalent && !grantedByLearned.ContainsKey(f.RowName) && !grantedByAccount.Contains(f.RowName)))
            {
                findings.Add(new(SaveCheckSeverity.Note, area,
                    $"The flag {flag.Name} is on, but no learned talent gives it (its talent was unlearned or removed).",
                    $"Turn off {flag.Name}", () => flag.IsUnlocked = false));
            }

            if (page.OverBudgetOf(character) is { } over)
            {
                // Mission talent points count only while their reward is on in the account's Unlocks,
                // so say what was counted and which of those rewards are off.
                var source = over.Contains("Talents", StringComparison.Ordinal) ? page.TalentPointsSource(character) : null;
                IReadOnlyList<(string Name, int Points)> rewardsOff = source is null ? [] : page.TalentPointRewardsOff;
                var counted = source is null ? "" : $" Talents points counted: {source}.";
                var off = rewardsOff.Count == 0 ? ""
                    : $" Rewards that give talent points are off: {string.Join(", ", rewardsOff.Select(r => $"{r.Name} (+{r.Points})"))}. If you finished those missions, turn them on in Unlocks.";
                findings.Add(new(SaveCheckSeverity.Note, area,
                    $"More ranks than points: {over}.{counted}{off} The game keeps them, but nothing more can be bought in those trees until under (Talents tab › Change points per level)."));
            }

            foreach (var flag in character.Flags.Where(f => f.IsUnlocked && f.Kind == FlagKind.Unknown))
            {
                findings.Add(UnknownFlag(area, flag));
            }
        }

        // A flag past the end of the game's table: a mod that adds flags may use it, so its fix is never in Fix all.
        static SaveCheckFinding UnknownFlag(string area, SaveFlagViewModel flag) =>
            new(SaveCheckSeverity.Note, area, $"{flag.Name} isn't in the game's flag table (from a mod, or removed).", $"Turn off {flag.Name}", () => flag.IsUnlocked = false)
            {
                SafeInFixAll = false,
            };

        // --- Account ---
        foreach (var currency in page.Currencies)
        {
            if (long.TryParse(currency.CountText, out var count) && count < 0)
            {
                findings.Add(new(SaveCheckSeverity.Problem, "Account", $"{currency.Label} is negative ({count:N0}).", $"Set {currency.Label} to 0", () => currency.CountText = "0"));
            }

            if (currency.IsUnknown)
            {
                findings.Add(new(SaveCheckSeverity.Note, "Account", $"{currency.Label}: the game has no such currency and ignores it.",
                    $"Take {currency.MetaRow} out", () => page.RemoveCurrencyCommand.Execute(currency))
                {
                    SafeInFixAll = currency.Source?.IsRemovable == true,
                });
            }
            else if (!currency.IsGameCurrency && currency.Source is null)
            {
                findings.Add(new(SaveCheckSeverity.Note, "Account",
                    $"{currency.Label}: not in the game's currency table as Starlink last read it (from a mod, or a game update). It's left as it is."));
            }
        }

        foreach (var flag in page.AccountFlags.Where(f => f.IsUnlocked && f.Kind == FlagKind.Unknown))
        {
            findings.Add(UnknownFlag("Account", flag));
        }

        foreach (var talent in page.WorkshopTalents.Where(t => t.Rank > 0))
        {
            AddRankFinding(findings, "Account", talent, page.ModSources);
            foreach (var (table, flagRow) in rules.GetValueOrDefault(talent.RowName)?.RequiredFlags ?? [])
            {
                if (table == "D_AccountFlags" && accountFlags.GetValueOrDefault(flagRow) is { IsUnlocked: false } flag)
                {
                    findings.Add(new(SaveCheckSeverity.Warning, "Account",
                        $"{talent.DisplayName} is researched, but the unlock it needs ({flag.Name}) is off.",
                        $"Turn on {flag.Name}", () => flag.IsUnlocked = true));
                }
            }
        }

        foreach (var (mission, rewards) in page.MissionRewards)
        {
            if (mission.Rank == 0)
            {
                continue;
            }

            foreach (var reward in rewards.Where(r => !r.IsUnlocked))
            {
                findings.Add(new(SaveCheckSeverity.Warning, "Account",
                    $"The mission {mission.DisplayName} is done, but its reward {reward.Name} is off.",
                    $"Turn on {reward.Name}", () => reward.IsUnlocked = true));
            }
        }

        // --- DLC and Supporter Edition (harmless for people without the DLC): notes only, never in Fix all, one per pack.
        //     The flags file is the game's cache; the game checks ownership itself when it starts. ---
        var packs = ByRow(page.BinaryFlags);
        if (packs.Count > 0)
        {
            var usedFromPack = new Dictionary<SaveFlagViewModel, List<string>>();
            var packLabels = new Dictionary<SaveFlagViewModel, string>();
            foreach (var talent in page.Characters.SelectMany(c => c.Talents).Concat(page.WorkshopTalents).Where(t => t.Rank > 0))
            {
                foreach (var (table, row) in rules.GetValueOrDefault(talent.RowName)?.RequiredFlags ?? [])
                {
                    if (table == "D_DLCPackageData" && packs.GetValueOrDefault(row) is { IsUnlocked: false } pack)
                    {
                        (usedFromPack.TryGetValue(pack, out var list) ? list : usedFromPack[pack] = []).Add(talent.DisplayName);
                        packLabels[pack] = names.DlcPackLabel(row);
                    }
                }
            }

            foreach (var (pack, used) in usedFromPack)
            {
                var things = used.Distinct().ToList();
                findings.Add(new(SaveCheckSeverity.Note, DlcArea,
                    $"{things.Count} learned or researched thing{(things.Count == 1 ? " is" : "s are")} for {packLabels[pack]} ({string.Join(", ", things.Take(4))}{(things.Count > 4 ? ", …" : "")}), "
                    + "which is off in the save's DLC list. Turning it on writes it into that list, but Icarus rebuilds the list from what your account owns each time it starts, so it may be off again after you play. Optional.",
                    $"Turn on {pack.Name}", () => pack.IsUnlocked = true));
            }
        }

        // --- Bestiary ---
        foreach (var entry in page.BestiaryEntries.Where(b => b.PointsRequired > 0 && b.EffectivePoints > b.PointsRequired))
        {
            findings.Add(new(SaveCheckSeverity.Note, "Bestiary", $"{entry.DisplayName} has {entry.EffectivePoints:N0} points, more than the {entry.PointsRequired:N0} it needs. Harmless.",
                $"Set {entry.DisplayName} to {entry.PointsRequired:N0}", () => entry.PointsText = entry.PointsRequired.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        // Rows the game's tables don't have (like RockDog): a mod's you have stay; only what's known
        // to come from nothing you have can go.
        var creatureTableRead = names.BestiaryCreatures.Count > 0;
        foreach (var entry in page.BestiaryEntries.Where(b => !b.IsInGameTables && b.EffectivePoints > 0))
        {
            if (NotInGame("Bestiary", entry.DisplayName, "creature", entry.Source, creatureTableRead, () => entry.PointsText = "0") is { } finding)
            {
                findings.Add(finding);
            }
        }

        var accoladeTableRead = names.Accolades.Count > 0;
        foreach (var accolade in page.Accolades.Where(a => !a.IsInGameTables && a.IsCompleted))
        {
            if (NotInGame("Accolades", accolade.DisplayName, "accolade", accolade.Source, accoladeTableRead, () => accolade.IsCompleted = false) is { } finding)
            {
                findings.Add(finding);
            }
        }

        // A null source isn't "no mod gives it": the installed mods may not be read yet, or couldn't
        // be (or the extracted tables are older than the game). Such a row only gets a note.
        static SaveCheckFinding? NotInGame(string area, string name, string what, SaveRowSource? source, bool tableRead, Action takeOut) => source switch
        {
            { IsRemovable: true } => new(SaveCheckSeverity.Note, area, $"{name}: the game has no such {what} and ignores it.", $"Take {name} out", takeOut),
            { } kept => new(SaveCheckSeverity.Note, area, $"{name}: the game has no such {what}. {kept.Label}, so it stays."),
            null when tableRead => new(SaveCheckSeverity.Note, area,
                $"{name} isn't in the game's tables as Starlink last read them (from a mod, or a game update: run Refresh game data in Settings). It's left as it is."),
            // The game's table wasn't extracted: nothing to compare with.
            null => null,
        };

        // --- Mounts (from the list itself; what's inside each mount comes with the mount editor) ---
        // Each finding names its mount: two mounts called the same had one row whose fix reached only the first.
        void AddForMount(SaveMountViewModel mount, SaveCheckFinding finding) => findings.Add(finding with { Owner = mount });

        var mountTypes = names.MountTypeRowNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mount in page.Mounts)
        {
            if (mountTypes.Count > 0 && !mountTypes.Contains(mount.TypeRowName))
            {
                AddForMount(mount, new(SaveCheckSeverity.Warning, "Mounts", $"{mount.Name}: the game has no mount type {mount.TypeRowName} (from a mod, or removed)."));
            }

            if (slotFolder is not null && SaveJson.String(mount.Node["MountIconName"]) is { Length: > 0 } icon)
            {
                // The name comes from the save: a path in it (a full one, a network one, "..\") is
                // never looked up. Real names are plain numbers ("275334").
                if (!AssetPathGuard.IsSimpleFileName(icon + ".exr"))
                {
                    AddForMount(mount, new(SaveCheckSeverity.Note, "Mounts",
                        $"{mount.Name}: the save's picture name for it isn't a plain file name (edited by hand?), so it wasn't looked up. The game makes a new portrait if it needs one."));
                }
                else if (!File.Exists(Path.Combine(slotFolder, "Mounts", icon + ".exr")))
                {
                    AddForMount(mount, new(SaveCheckSeverity.Note, "Mounts", $"{mount.Name} has no portrait picture; the game makes a new one."));
                }
            }
        }

        foreach (var mount in page.Mounts)
        {
            if (mount.InsideRefusal is { } why)
            {
                AddForMount(mount, new(SaveCheckSeverity.Note, "Mounts", $"{mount.Name}: only its name and level in the list can be edited, because {why}."));
            }
            else if (mount.OverBudget is not null)
            {
                AddForMount(mount, new(SaveCheckSeverity.Note, "Mounts", $"{mount.Name}: {mount.TalentSummary}. The game keeps the ranks, but nothing more can be bought until under."));
            }

            // Once its fix was made the names agree at Save: the blob's copy only changes then.
            if (mount.Blob?.Name is { } blobName && blobName != mount.Name && !mount.NameSyncPending)
            {
                AddForMount(mount, new(SaveCheckSeverity.Warning, "Mounts",
                    $"{mount.Name}: the game's own copy of its name is \"{blobName}\" (the two drifted apart; the game may show either).",
                    $"Use \"{mount.Name}\" for both", mount.SyncNameOnSave));
            }
        }

        foreach (var shared in page.Mounts.GroupBy(m => SaveJson.String(m.Node["MountIconName"]) ?? "").Where(g => g.Key.Length > 0 && g.Count() > 1))
        {
            findings.Add(new(SaveCheckSeverity.Problem, "Mounts",
                $"{string.Join(" and ", shared.Select(m => m.Name))} share one mount ID; the game may mix them up. Usually a copy made by hand."));
        }

        // --- The same entry listed twice in a file ---
        // Each its own label: findings sharing a fix label are merged into one row below.
        foreach (var (area, what, message, merge) in page.DuplicateRows())
        {
            findings.Add(new(SaveCheckSeverity.Warning, area, message, $"Keep one of each ({what})", merge));
        }

        // --- Items ---
        foreach (var item in page.MetaInventoryItems.Where(i => i.Source?.Origin == SaveRowOrigin.Misnamed))
        {
            findings.Add(new(SaveCheckSeverity.Warning, "Items", $"{item.DisplayName}: {item.Source!.Label}"));
        }

        // One row per fix: 14 talents needing the same unlock used to give 14 "Turn on X" rows.
        // Per character or mount, not per name: two called the same had one row whose fix
        // only reached the first of them.
        var merged = findings
            .GroupBy(f => f.FixLabel is null ? (object)f : (f.Severity, f.Area, f.FixLabel, f.Owner))
            .Select(g => g.Count() == 1 ? g.First() : g.First() with { Message = $"{g.First().Message} (and {g.Count() - 1} more like it)" });
        return [.. merged.OrderBy(f => f.Severity)];
    }

    /// <summary>
    /// A rank above the highest the game's table gives, or an installed mod's own D_Talents gives
    /// (a mod can add Rewards tiers). A sure Problem only when the installed mods were read whole;
    /// otherwise a mod (or a game update newer than the extracted tables) may allow it, so it's a note.
    /// </summary>
    private static void AddRankFinding(List<SaveCheckFinding> findings, string area, SaveTalentViewModel talent, SaveModSources.Index? index)
    {
        var max = Math.Max(talent.MaxRank, index?.InstalledMaxRank(talent.RowName) ?? 0);
        if (talent.MaxRank <= 0 || talent.Rank <= max)
        {
            return;
        }

        findings.Add(index is { CanTellInstalled: true }
            ? new(SaveCheckSeverity.Problem, area,
                $"{talent.DisplayName} is at rank {talent.Rank}; the game's highest is {max}.",
                $"Set {talent.DisplayName} to rank {max}", () => talent.Rank = max)
            : new(SaveCheckSeverity.Note, area,
                $"{talent.DisplayName} is at rank {talent.Rank}; the game's own table allows {max}. A mod may allow more, so it's left as it is."));
    }

    private static Dictionary<string, SaveFlagViewModel> ByRow(IEnumerable<SaveFlagViewModel> flags)
    {
        var byRow = new Dictionary<string, SaveFlagViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var flag in flags)
        {
            byRow.TryAdd(flag.RowName, flag);
        }

        return byRow;
    }
}
