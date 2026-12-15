using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's judge of a soldier's 22-slot loadout (WO 2026-12-09 MAG custom
/// loadouts, Part B), and the translation between the brain's
/// <see cref="CustomLoadoutSpec"/> and <see cref="MagLoadout"/>. The rules
/// are MAG's own data: the PMC's armory, each item's slots, the level the
/// armory shows it from, ownership (2.12: price 0 or bought; 1.00: unlocked
/// by a skill, the look free), the level's loadout budget, attachments the
/// weapon takes and the sight it requires, the uniform worn over the armour
/// and apparel that fits it, no item twice in Gear1/Gear2. A loadout that
/// breaks any of them is refused, never sent to a client.
/// </summary>
internal sealed class MagLoadoutValidator(GameData data, MagSkillTable table)
{
    private readonly Items _items = data.Items;
    private readonly bool _economy = data.Items.Armory.Any(a => a.Equipment.Any(e => e.Price is not null));

    public GameData Data => data;

    private ItemArmoryEntry? EntryOf(int faction, int item) => _items.ArmoryOf(faction)?.Equipment.FirstOrDefault(e => e.Item == item);

    /// <summary>The loadout budget at a level (the level table's loadoutBudget).</summary>
    public int BudgetAt(int level) => level > 0 && level < table.Levels.Count ? table.Levels[level].LoadoutBudget
        : table.Levels.Count > 1 ? table.Levels[^1].LoadoutBudget : 0;

    /// <summary>Whether the soldier may use <paramref name="item"/>: 2.12 price 0 or bought; 1.00 the look is free, the rest unlocked by a skill.</summary>
    public bool Owns(MagCharacter soldier, ItemData item)
    {
        if (EntryOf(soldier.Faction, item.Id) is not { } entry)
            return false;
        if (_economy)
            return (entry.Price ?? 0) == 0 || soldier.HasItem(item.Bit);
        return item.ArmorySlot is BotLoadoutCatalog.ArmoryApparelHead or BotLoadoutCatalog.ArmoryApparelFace or BotLoadoutCatalog.ArmoryUniform
            || soldier.HasItem(item.Bit);
    }

    /// <summary>The loadout's cost against the budget.</summary>
    public int CostOf(MagLoadout loadout, int faction) =>
        loadout.Items.Where(i => i != MagLoadout.Empty).Sum(i => EntryOf(faction, i)?.BudgetCost ?? 0);

    /// <summary>Every MAG rule the loadout breaks for this soldier (empty when legal).</summary>
    public List<string> Validate(MagLoadout loadout, MagCharacter soldier, IReadOnlyList<ushort[]> defaultKits)
    {
        List<string> errors = [];
        if (loadout.Items.Length != MagLoadout.Slots)
        {
            errors.Add($"{loadout.Items.Length} slots, not {MagLoadout.Slots}");
            return errors;
        }
        ItemData? At(int slot) => loadout.Items[slot] == MagLoadout.Empty ? null : _items.Find(loadout.Items[slot]);
        string Name(int slot) => At(slot)?.Name ?? $"item {loadout.Items[slot]}";
        for (int slot = 0; slot < MagLoadout.Slots; slot++)
        {
            ushort id = loadout.Items[slot];
            if (id == MagLoadout.Empty)
                continue;
            if (_items.Find(id) is not { } item)
            {
                errors.Add($"slot {slot}: unknown item {id}");
                continue;
            }
            if (id > 0xFFF)
                errors.Add($"slot {slot}: {item.Name}'s id {id} does not fit 12 bits");
            if (item.Faction is { } f && f != soldier.Faction)
                errors.Add($"slot {slot}: {item.Name} is PMC {f}'s, the soldier is PMC {soldier.Faction}'s");
            if (BotLoadoutCatalog.FixedSlots.Contains(slot))
            {
                // The fixed slots carry what the PMC's default kits carry there.
                if (!item.DefaultKitSlots.Contains(slot) || !defaultKits.Any(k => k.Length > slot && k[slot] == id))
                    errors.Add($"slot {slot}: {item.Name} is not the PMC's default {slot}");
                continue;
            }
            if (!item.ItemSlots.Contains(slot))
                errors.Add($"slot {slot}: {item.Name} does not go there");
            if (EntryOf(soldier.Faction, id) is not { } entry)
            {
                errors.Add($"slot {slot}: {item.Name} is not in PMC {soldier.Faction}'s armory");
                continue;
            }
            if (_economy && entry.Level > soldier.Level)
                errors.Add($"slot {slot}: {item.Name} is from level {entry.Level}, the soldier is {soldier.Level}");
            if (!Owns(soldier, item))
                errors.Add($"slot {slot}: {item.Name} is not owned");
        }
        if (loadout.Items[0] == MagLoadout.Empty)
            errors.Add("no primary weapon");
        if (loadout.Items[1] == MagLoadout.Empty)
            errors.Add("no sidearm");
        if (loadout.Items[12] == MagLoadout.Empty)
            errors.Add("no armour");
        if (loadout.Items[13] == MagLoadout.Empty)
            errors.Add("no uniform");
        if (loadout.Items[4] != MagLoadout.Empty && loadout.Items[4] == loadout.Items[5])
            errors.Add($"{Name(4)} in both gear slots");
        int budget = BudgetAt(soldier.Level), cost = CostOf(loadout, soldier.Faction);
        if (budget > 0 && cost > budget)
            errors.Add($"costs {cost}, the level {soldier.Level} budget is {budget}");

        // Attachments: on a weapon that takes them; the weapon's required sight and underbarrel present.
        foreach ((int weaponSlot, int[] attachSlots) in new[] { (0, new[] { 14, 15, 16, 17 }), (1, new[] { 18, 19, 20 }), (3, new[] { 21 }) })
        {
            ItemData? weapon = At(weaponSlot);
            foreach (int a in attachSlots)
            {
                if (At(a) is not { } attachment)
                    continue;
                if (weapon is null)
                    errors.Add($"slot {a}: {attachment.Name} with no weapon in slot {weaponSlot}");
                else if (weapon.Details?.Attachments?.Contains(attachment.Name, StringComparer.OrdinalIgnoreCase) != true)
                    errors.Add($"slot {a}: {attachment.Name} does not fit {weapon.Name}");
            }
            if (weapon?.Details is { } d)
            {
                int sightSlot = attachSlots[0];
                if (d.RequiredSight is not null && loadout.Items[sightSlot] == MagLoadout.Empty)
                    errors.Add($"{weapon.Name} needs a sight in slot {sightSlot}");
                if (weaponSlot == 0 && d.RequiredUnderbarrel is not null && loadout.Items[17] == MagLoadout.Empty)
                    errors.Add($"{weapon.Name} needs its underbarrel in slot 17");
            }
        }

        // The look: the uniform is worn over this armour; apparel fits it.
        if (At(12) is { } armour)
        {
            if (At(13) is { } uniform && !string.Equals(uniform.Details?.ArmorDependency, armour.Name, StringComparison.OrdinalIgnoreCase))
                errors.Add($"uniform {uniform.Name} is not worn over {armour.Name}");
            foreach (int slot in new[] { 10, 11 })
                if (At(slot) is { Details.ValidArmor: { Count: > 0 } valid } apparel && !valid.Contains(armour.Name, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"{apparel.Name} does not fit {armour.Name}");
        }
        return errors;
    }

    /// <summary>
    /// The brain's loadout as MAG's 22 slots: the fixed slots from the PMC's
    /// first default kit, the brain's picks in their slots, the weapons'
    /// required sights where the brain left the slot empty, and a legal
    /// uniform (the soldier's own pick for this armour if any, else the first
    /// owned one worn over it) and apparel dropped if it does not fit.
    /// </summary>
    public MagLoadout ToMag(CustomLoadoutSpec spec, MagCharacter soldier, IReadOnlyList<ushort[]> defaultKits)
    {
        MagLoadout loadout = new();
        if (defaultKits.Count > 0)
            foreach (int slot in BotLoadoutCatalog.FixedSlots)
                if (slot < defaultKits[0].Length)
                    loadout.Items[slot] = defaultKits[0][slot];
        foreach ((string category, List<string> ids) in spec.Slots)
        {
            if (!BotLoadoutCatalog.SlotsOf.TryGetValue(category, out int[]? slots))
                continue;
            for (int i = 0; i < ids.Count && i < slots.Length; i++)
                if (BotLoadoutCatalog.ItemOf(ids[i]) is int item && item is >= 0 and <= 0xFFF)
                    loadout.Items[slots[i]] = (ushort)item;
        }
        foreach ((int weaponSlot, int sightSlot) in new[] { (0, 14), (1, 18), (3, 21) })
            if (loadout.Items[sightSlot] == MagLoadout.Empty && _items.Find(loadout.Items[weaponSlot])?.Details?.RequiredSight is { } sight
                && _items.FindByName(sight) is { } sightItem)
                loadout.Items[sightSlot] = (ushort)sightItem.Id;
        if (loadout.Items[17] == MagLoadout.Empty && _items.Find(loadout.Items[0])?.Details?.RequiredUnderbarrel is { } under && _items.FindByName(under) is { } underItem)
            loadout.Items[17] = (ushort)underItem.Id;
        if (_items.Find(loadout.Items[12]) is { } armour)
        {
            ItemData? uniform = _items.Find(loadout.Items[13]);
            if (uniform is null || !string.Equals(uniform.Details?.ArmorDependency, armour.Name, StringComparison.OrdinalIgnoreCase) || !Owns(soldier, uniform))
            {
                ItemData? pick = (_items.ArmoryOf(soldier.Faction)?.Equipment ?? [])
                    .Select(e => _items.Find(e.Item))
                    .FirstOrDefault(i => i is not null && string.Equals(i.Details?.ArmorDependency, armour.Name, StringComparison.OrdinalIgnoreCase) && Owns(soldier, i));
                loadout.Items[13] = pick is null ? MagLoadout.Empty : (ushort)pick.Id;
            }
            foreach (int slot in new[] { 10, 11 })
                if (_items.Find(loadout.Items[slot]) is { } apparel
                    && (apparel.Details?.ValidArmor is { Count: > 0 } valid && !valid.Contains(armour.Name, StringComparer.OrdinalIgnoreCase) || !Owns(soldier, apparel)))
                    loadout.Items[slot] = MagLoadout.Empty;
        }
        return loadout;
    }

    /// <summary>A MAG loadout as the brain sees it (the fixed slots left out).</summary>
    public static CustomLoadoutSpec FromMag(MagLoadout loadout, int index, bool valid)
    {
        CustomLoadoutSpec spec = new() { Index = index, Valid = valid };
        foreach ((string category, int[] slots) in BotLoadoutCatalog.SlotsOf)
        {
            List<string> ids = [.. slots.Where(s => s < loadout.Items.Length && loadout.Items[s] != MagLoadout.Empty).Select(s => BotLoadoutCatalog.IdOf(loadout.Items[s]))];
            if (ids.Count > 0)
                spec.Slots[category] = ids;
        }
        return spec;
    }

    /// <summary>
    /// The brain's loadout if MAG's rules accept it; null (with the reasons)
    /// when they do not, and the soldier keeps what it has in that slot.
    /// </summary>
    public MagLoadout? Accept(CustomLoadoutSpec spec, MagCharacter soldier, IReadOnlyList<ushort[]> defaultKits, out List<string> errors)
    {
        MagLoadout loadout = ToMag(spec, soldier, defaultKits);
        errors = Validate(loadout, soldier, defaultKits);
        return errors.Count == 0 ? loadout : null;
    }

    /// <summary>The first of the PMC's default kits that is legal for the soldier (the rifleman's at level 1), or null.</summary>
    public MagLoadout? LegalDefault(MagCharacter soldier, IReadOnlyList<ushort[]> defaultKits, int prefer = 0)
    {
        for (int n = 0; n < defaultKits.Count; n++)
        {
            ushort[] kit = defaultKits[(prefer + n) % defaultKits.Count];
            MagLoadout loadout = new() { Items = [.. kit] };
            if (Validate(loadout, soldier, defaultKits).Count == 0)
                return loadout;
        }
        return null;
    }
}
