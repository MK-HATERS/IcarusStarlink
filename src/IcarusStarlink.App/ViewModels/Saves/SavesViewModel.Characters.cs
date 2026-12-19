using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Input;
using IcarusStarlink.App.Services;
using IcarusStarlink.App.Views;

namespace IcarusStarlink.App.ViewModels;

public sealed partial class SavesViewModel
{
    /// <summary>MetaResources entries taken out, written at the next Save (a save can carry one the game never had, like Exotic_stabilized).</summary>
    private readonly List<SaveCurrencyViewModel> _removedCurrencies = [];

    /// <summary>
    /// One row per MetaResources entry. A currency is the game's when the extracted D_MetaCurrency
    /// has it (a game update can add one); without that table, when it's one of the eight the game
    /// had when this was written. An entry with a key the game doesn't have (Exotic_stabilized, in
    /// a real save) still shows, under its raw name, said to be one.
    /// </summary>
    private void BuildCurrencies()
    {
        Currencies.Clear();
        if (_profile?["MetaResources"] is not JsonArray resources)
        {
            return;
        }

        var gameRows = _gameNames.GameCurrencyRows;
        var tableRead = gameRows.Count > 0;
        foreach (var resource in resources.OfType<JsonObject>())
        {
            var key = SaveJson.String(resource["MetaRow"]) ?? "?";
            var isGame = tableRead ? gameRows.Contains(key) : SaveGameNames.CurrencyLabels.ContainsKey(key);
            var label = SaveGameNames.CurrencyLabels.GetValueOrDefault(key)
                ?? (isGame ? SaveGameNames.HumanizeMountType(key) : $"{key} (not a game currency)");
            Currencies.Add(new SaveCurrencyViewModel(resource, label, NotifyDirtyChanged)
            {
                IsGameCurrency = isGame,
                GameTableRead = tableRead,
            });
        }

        // The game adds a currency's entry only once the player first earns some, so a save can lack
        // Uranium Rods or Flux entirely. Those show as 0 and can be set like the rest.
        var inSave = Currencies.Select(c => c.MetaRow).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = SaveGameNames.CurrencyLabels.Keys.Where(k => !tableRead || gameRows.Contains(k));
        foreach (var row in known.Concat(tableRead ? gameRows.Order(StringComparer.OrdinalIgnoreCase) : []))
        {
            if (inSave.Add(row))
            {
                var label = SaveGameNames.CurrencyLabels.GetValueOrDefault(row) ?? SaveGameNames.HumanizeMountType(row);
                Currencies.Add(SaveCurrencyViewModel.NotInSave(row, label, NotifyDirtyChanged));
            }
        }
    }

    /// <summary>At save time: a changed currency the save had no entry for gets one at the end of MetaResources.</summary>
    private static void AddMissingCurrencyEntry(JsonObject? profile, SaveCurrencyViewModel currency)
    {
        if (currency.IsMissingFromSave && profile?["MetaResources"] is JsonArray resources)
        {
            resources.Add(currency.Node);
        }
    }

    /// <summary>Takes a currency the game doesn't have out of the save. A real one, or a mod's you have, can't be: set it to 0 instead.</summary>
    [RelayCommand]
    private void RemoveCurrency(SaveCurrencyViewModel? currency)
    {
        if (currency is not { IsUnknown: true } || !TakeOutCurrency(currency))
        {
            return;
        }

        _activityLog.Log($"{currency.Label} will be taken out of the save when you save.", IcarusStarlink.Core.Activity.ActivityEntryKind.Info);
        NotifyDirtyChanged();
        RunSaveCheck();
    }

    /// <summary>Off the page now, out of MetaResources at the next Save.</summary>
    private bool TakeOutCurrency(SaveCurrencyViewModel currency)
    {
        if (!Currencies.Remove(currency))
        {
            return false;
        }

        _removedCurrencies.Add(currency);
        _profileFieldsDirty = true;
        return true;
    }

    /// <summary>At save time, after the backup: the removed entries go out of MetaResources.</summary>
    private void ApplyCurrencyRemovals(JsonObject profile)
    {
        if (_removedCurrencies.Count == 0 || profile["MetaResources"] is not JsonArray resources)
        {
            return;
        }

        foreach (var currency in _removedCurrencies)
        {
            resources.Remove(currency.Node);
        }
    }

    partial void OnSelectedCharacterChanged(SaveCharacterViewModel? oldValue, SaveCharacterViewModel? newValue)
    {
        // The Level box's error is about the XP it would set: once the XP box is edited it no longer applies.
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnSelectedCharacterPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnSelectedCharacterPropertyChanged;
        }

        RefreshFlagFilter();
        RefreshTalentFilter();
        LevelError = null;
        OnPropertyChanged(nameof(SelectedLevelText));
        OnPropertyChanged(nameof(CanSetLevel));
    }

    private void OnSelectedCharacterPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SaveCharacterViewModel.XpText))
        {
            LevelError = null;
        }
    }

    /// <summary>Click a card to edit that character — Overview card → Characters tab with that character selected.</summary>
    [RelayCommand]
    private void EditCharacter(SaveCharacterViewModel? character)
    {
        if (character is null)
        {
            return;
        }

        SelectedCharacter = character;
        SelectedTabIndex = 1;
    }

    /// <summary>
    /// Clones the selected character's own JsonObject wholesale (deep clone — a JsonNode can only
    /// ever belong to one parent, so the clone must be fully independent before it's added
    /// anywhere, same reasoning every other DeepClone call in this class already relies on). ChrSlot
    /// is the real identifier the game itself uses to keep characters distinct in Characters.json
    /// (confirmed against a real save: every character carries one, and the profile's own
    /// NextChrSlot is exactly the counter the game increments each time it hands out a new one) —
    /// two characters sharing a ChrSlot would be a genuine collision, not just a cosmetic one, so
    /// the duplicate gets a freshly allocated slot via AllocateNextChrSlot() rather than a copy of
    /// the source's. CharacterName carries no such uniqueness requirement in the format, but
    /// "(Copy)" is still appended so the new entry doesn't look identical to its source in every
    /// list this page shows it in (Overview cards, the Characters list).
    /// </summary>
    [RelayCommand]
    private void DuplicateCharacter(SaveCharacterViewModel? character)
    {
        if (character is null)
        {
            return;
        }

        // The character as edited, not as last saved (the "(Copy)" name already followed the edit).
        var clone = character.Node.DeepClone().AsObject();
        character.ApplyTo(clone);
        clone["ChrSlot"] = AllocateNextChrSlot();
        var newName = $"{character.Name} (Copy)";
        clone["CharacterName"] = newName;

        var newCharacter = new SaveCharacterViewModel(clone, _gameNames, NotifyDirtyChanged);

        // Its rows get what a loaded character's get: the DLC notes and where a mod's talent comes
        // from (they had neither, so Remove leftovers missed the copy's leftovers).
        ApplyPackNotes(newCharacter.Talents);
        ClassifyTalents(newCharacter.Talents);

        // Kept adjacent to the source in both lists — purely cosmetic (order has no meaning to the
        // game; SaveCharacters below writes the whole array regardless of order), but it keeps the
        // duplicate easy to find right next to what it was duplicated from.
        var nodeIndex = _characterNodes.IndexOf(character.Node);
        _characterNodes.Insert(nodeIndex >= 0 ? nodeIndex + 1 : _characterNodes.Count, clone);
        var vmIndex = Characters.IndexOf(character);
        Characters.Insert(vmIndex >= 0 ? vmIndex + 1 : Characters.Count, newCharacter);

        _charactersListDirty = true;
        SelectedCharacter = newCharacter;
        NotifyDirtyChanged();
        NotifyLeftoversChanged();
        StatusMessage = $"Duplicated '{character.Name}' as '{newName}' (slot {SaveJson.Int(clone["ChrSlot"])}) — click Save player data to make it permanent.";
    }

    /// <summary>
    /// The next ChrSlot value nothing currently on this profile is using. Starts from the
    /// profile's own NextChrSlot (exactly what the game itself would hand out next) but never
    /// trusts it blindly — same defensive posture as BuildAccountFlags/BuildBinaryFlags' own
    /// Math.Max fallbacks elsewhere in this class — in case a save's NextChrSlot is stale, missing,
    /// or a prior duplicate already consumed it without the profile having been reloaded. Also
    /// advances NextChrSlot past the value just handed out, so the game itself (or a second
    /// Duplicate right after this one) can't be handed the same slot next.
    /// </summary>
    private int AllocateNextChrSlot()
    {
        var used = _characterNodes.Select(n => SaveJson.Int(n["ChrSlot"]) ?? -1).Where(id => id >= 0).ToHashSet();
        var candidate = SaveJson.Int(_profile?["NextChrSlot"]) ?? (used.Count == 0 ? 0 : used.Max() + 1);
        while (used.Contains(candidate))
        {
            candidate++;
        }

        if (_profile is not null)
        {
            _profile["NextChrSlot"] = candidate + 1;
            _profileFieldsDirty = true;
        }

        return candidate;
    }

    /// <summary>
    /// Deleting a whole character is far more consequential than any other destructive list-edit on
    /// this page (talents, flags, cosmetics, XP — the character's entire progress, gone), which is
    /// why this one confirms first via IDialogService — unlike DeleteMetaInventoryItem/DeleteMount,
    /// which mirror this page's usual "staged edit, Save's own confirm covers it" pattern, since
    /// losing one item or one mount is a much smaller loss to walk back from.
    /// </summary>
    [RelayCommand]
    private void DeleteCharacter(SaveCharacterViewModel? character)
    {
        if (character is null)
        {
            return;
        }

        var confirm = _dialogService.Confirm(
            $"Permanently remove '{character.Name}' from this save slot?\n\n"
            + "This deletes the character's entire progress — talents, flags, cosmetics, XP, everything — the next time you save.",
            "Delete character", ThemedConfirmSeverity.Warning);
        if (!confirm)
        {
            return;
        }

        // Read before removing: the list drops the selection of an item taken out of it, which
        // used to leave no character selected.
        var wasSelected = ReferenceEquals(SelectedCharacter, character);
        _characterNodes.Remove(character.Node);
        Characters.Remove(character);
        if (wasSelected)
        {
            SelectedCharacter = Characters.FirstOrDefault();
        }

        _charactersListDirty = true;
        NotifyDirtyChanged();
        NotifyLeftoversChanged();
        StatusMessage = $"Removed '{character.Name}' — click Save player data to make it permanent.";
    }
}
