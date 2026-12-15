using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// MAG's gear as the brain is told about it (BotBrain WO-v2-equipment; the
/// vocabulary the owner agreed 2026-11-22): each kind of item once, by its
/// use and effects and its numbers, under a small manifest id the brain
/// knows it by. MAG's names, ids and factions stay here. Numbers are the
/// item files' (Data/v212: mag-items.json, mag-ammo.json,
/// mag-battle-rules.json) unless marked [guess]; RE-Work's
/// BotBrain/iteration/equipment-research.md has where each comes from.
/// </summary>
internal static class BotGear
{
    // Manifest ids. Guns first (their class steers the brain's loadout pick), then gear.
    public const int Rifle = 1, Sniper = 2, MachineGun = 3, Shotgun = 4;
    public const int FirstAid = 10, Medkit = 11, Frag = 12, Smoke = 13, RepairKit = 14, Rocket = 15, GuidedRocket = 16,
        Flash = 17, Gas = 18, Claymore = 19, AntiTankMine = 20,
        // Passive gear (2026-12-10): it changes only what the carrier's side knows (BotBrain World.Gear.Passive.cs).
        AcousticLocator = 21, MotionTracker = 22, ExplosiveDetector = 23, SatelliteJammer = 24;
    /// <summary>The item of a resupply point (a pickup entity, BotSupply.cs): not carried.</summary>
    public const ushort SupplyPoint = 30;

    /// <summary>Gear item slots of a MAG loadout, in the order their cooldown bytes go to the brain: Heavy, Gear1, Gear2.</summary>
    public static readonly int[] GearSlots = [3, 4, 5];

    /// <summary>The ItemSlot MAG's kits carry weapons and magazine attachments in (mag-items.json ITEM_SLOT).</summary>
    public const int PrimarySlot = 0, SecondarySlot = 1, PrimaryMagSlot = 15, SecondaryMagSlot = 19;

    /// <summary>
    /// Returns the carried weapon's magazine capacity (applying an extended magazine attachment in
    /// <see cref="PrimaryMagSlot"/>/<see cref="SecondaryMagSlot"/> if equipped) and reserve ammo
    /// (<c>magazineCapacity * (initialMagazineCount - 1)</c>) from <see cref="Items"/>.
    /// </summary>
    public static (int MagCapacity, int Reserve) WeaponAmmo(MagLoadout? carried, int weaponSlot, Items items)
    {
        if (carried is null || (uint)weaponSlot >= (uint)carried.Items.Length)
            return (BotGame.Magazine, BotGame.Magazine * 5);
        int itemId = carried.Items[weaponSlot];
        ItemDetails? details = items.Find(itemId)?.Details;
        if (details is null)
            return (BotGame.Magazine, BotGame.Magazine * 5);
        int magSlot = weaponSlot == PrimarySlot ? PrimaryMagSlot : SecondaryMagSlot;
        bool hasExtendedMag = (uint)magSlot < (uint)carried.Items.Length
            && carried.Items[magSlot] != MagLoadout.Empty
            && items.IsExtendedMagazine(carried.Items[magSlot]);
        int mag = hasExtendedMag && details.ExtendedMagazineCapacity is > 0 and var ext ? ext
            : details.MagazineCapacity is > 0 and var cap ? cap
            : BotGame.Magazine;
        int initialMags = details.InitialMagazineCount is > 0 and var count ? count : 6;
        int reserve = mag * Math.Max(0, initialMags - 1);
        return (mag, reserve);
    }

    /// <summary>
    /// How far a suppressed shot carries, as a share of a plain one's (the
    /// shot event's Value; spec 6.3): MAG's data has no number for it, so
    /// 0.35 is a [guess] (the owner's live check), and the Suppressor Sound
    /// Signature skill (kCharModSuppressorSoundSignature, negative) makes it
    /// quieter still. 0 means full loudness (no suppressor, or a turret).
    /// </summary>
    public const float SuppressedLoudness = 0.35f;

    /// <summary>The shot event's loudness for a shot from <paramref name="weaponSlot"/> of <paramref name="carried"/>: 0 (full) or a share below 1.</summary>
    public static float Loudness(MagLoadout? carried, int weaponSlot, Items items, float soundSignatureModifier = 0)
    {
        int muzzle = weaponSlot == SecondarySlot ? 20 : weaponSlot == PrimarySlot ? 16 : -1;
        if (carried is null || muzzle < 0 || muzzle >= carried.Items.Length || carried.Items[muzzle] == MagLoadout.Empty
            || items.Find(carried.Items[muzzle])?.Details?.AttachType != AttachTypeSuppressor)
            return 0;
        return Math.Clamp(SuppressedLoudness * (1 + soundSignatureModifier), 0.05f, 0.99f);
    }

    /// <summary>kAttachTypeSuppressor (mag-items.json enums.ATTACH_TYPE).</summary>
    public const int AttachTypeSuppressor = 3;

    /// <summary>
    /// A name for a loadout, for logs and the viewer: its gun, then its heavy
    /// and gear, by MAG's item names ("m4a1 + medkit + grenade_smoke_green").
    /// </summary>
    public static string LabelOf(MagLoadout loadout, Items items)
    {
        List<string> parts = [];
        foreach (int slot in new[] { PrimarySlot, 3, 4, 5 })
            if (slot < loadout.Items.Length && items.Find(loadout.Items[slot]) is { } item)
                parts.Add(item.Name);
        if (loadout.Items.Length > 16 && items.Find(loadout.Items[16]) is { Details.AttachType: AttachTypeSuppressor })
            parts.Insert(Math.Min(1, parts.Count), "suppressed");
        return parts.Count == 0 ? "empty" : string.Join(" + ", parts);
    }

    /// <summary>The manifest id of a MAG item; null for what the brain need not know (sidearm, knife, armour, PDA...).</summary>
    public static int? ManifestId(ItemData? item, Items items)
    {
        if (item is null)
            return null;
        string name = item.Name;
        switch (name)
        {
            case "first_aid_pack": return FirstAid;
            case "medkit": return Medkit;
            case "repairkit": return RepairKit;
        }
        if (name.StartsWith("grenade_frag", StringComparison.Ordinal)) return Frag;
        if (name.StartsWith("grenade_smoke", StringComparison.Ordinal)) return Smoke;
        if (name.StartsWith("grenade_flash", StringComparison.Ordinal)) return Flash;
        if (name.StartsWith("grenade_gas", StringComparison.Ordinal)) return Gas;
        if (name.StartsWith("claymore_mine", StringComparison.Ordinal)) return Claymore;
        if (name.StartsWith("anti_tank_mine", StringComparison.Ordinal)) return AntiTankMine;
        switch (name)
        {
            case "acoustic_locator": return AcousticLocator;
            case "motion_tracker": return MotionTracker;
            case "explosive_detector": return ExplosiveDetector;
            case "satellite_jammer": return SatelliteJammer;
        }
        return items.CategoryOf(item.Id) switch
        {
            "RocketLauncher" => name.EndsWith("_dumb", StringComparison.Ordinal) ? Rocket : GuidedRocket,
            "AssaultRifle" or "SubMachineGun" => Rifle,
            "Shotgun" => Shotgun,
            "SniperRifle" => Sniper,
            "MachineGun" => MachineGun,
            _ => null,
        };
    }

    /// <summary>The manifest id of the item that fires <paramref name="ammoId"/> (a grenade's, a rocket's); null for none.</summary>
    public static int? ManifestIdOfAmmo(string ammoId, Items items) =>
        ManifestId(items.All.FirstOrDefault(i => string.Equals(i.Details?.Ammo, ammoId, StringComparison.OrdinalIgnoreCase)), items);

    /// <summary>
    /// The items for the manifest: the three gun classes the kits use, and
    /// every gear kind a bot's kit can carry, with this build's numbers.
    /// Item 1 (the self heal) is the only one the body carries out so far;
    /// the rest are declared so the brain can weigh loadouts, and refused.
    /// </summary>
    public static List<ItemSpec> Manifest(GameData data, float magazine)
    {
        Items items = data.Items;
        ItemDetails? Details(string name) => items.FindByName(name)?.Details;
        ProjectileAmmo? Ammo(string itemName) => Details(itemName)?.Ammo is { } id ? data.Ammo.FindProjectile(id) : null;
        HealSettings? firstAid = data.BattleRules.HealOf("first_aid_pack"), medkit = data.BattleRules.HealOf("medkit");
        ProjectileAmmo? frag = Ammo("grenade_frag_green"), smoke = Ammo("grenade_smoke_green"), flash = Ammo("grenade_flash_green"),
            gas = Ammo("grenade_gas_green"), rocket = Ammo("smaw_dumb"), guided = Ammo("smaw"), claymore = Ammo("claymore_mine_green"), mine = Ammo("anti_tank_mine_green");
        int Count(string name, int fallback) => Details(name)?.InitialMagazineCount ?? fallback;
        float Cooldown(string name) => Details(name)?.CooldownTime ?? 0;
        ItemSpec Thrown(int id, string itemName, ProjectileAmmo? ammo, string effect) => new()
        {
            Id = id, Class = "thrown", Use = "throw", Effects = [effect], Count = Count(itemName, 2),
            FuseS = ammo?.DetonationTimer ?? 3, ThrowMS = ammo?.LaunchVelocity ?? 20, LoftDeg = ammo?.LoftAngle ?? 10,
            BlastM = effect == "blast" ? ammo?.FullDamageRadius ?? 0 : 0, BlastHalfM = effect == "blast" ? ammo?.HalfDamageRadius ?? 0 : 0,
            AreaM = effect == "blast" ? 0 : ammo?.FullDamageRadius ?? 0,
            EffectS = ammo?.Duration ?? 0,
            Targets = ["person"],
        };
        return
        [
            new ItemSpec { Id = Rifle, Class = "rifle", Fire = "auto", Mag = (int)magazine, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 80] },
            new ItemSpec { Id = Sniper, Class = "sniper", Fire = "semi", RangeM = [20, 150] },
            new ItemSpec { Id = MachineGun, Class = "lmg", Fire = "auto", RangeM = [5, 80] },
            // Shotguns (2026-11-28; "shotgun" is in the class vocabulary, ATTACH-PROTOCOL 233). The item files
            // carry no range, so [3, 20] m is a [guess], the brain's close-range cut being 40 m: the brain then
            // reads a shotgun kit as Brawler or Breacher, not as a rifle that is bad at 80 m.
            new ItemSpec { Id = Shotgun, Class = "shotgun", Fire = "semi", RangeM = [3, 20] },
            // First aid: half the health back over 3 s [data]; one charge with a 7 s cooldown [data], which
            // the wiki's "can be used repeatedly" reads as recharging: no per-life limit [guess].
            // The hands are busy about 1.5 s [guess: kCharModHealSelfAnimRate shortens it; the base time is not read].
            new ItemSpec { Id = FirstAid, Class = "heal_tool", Use = "self", Effects = ["heal"], Count = 0, CooldownS = Cooldown("first_aid_pack"),
                UseS = 1.5f, EffectS = firstAid?.Duration ?? 3, HealShare = (firstAid?.Percent ?? 50) / 100f },
            // Medkit: all the health back over 8 s, within 1.5–2 m (healRange, healRadius) [data]; revive needs the Resuscitation skill.
            new ItemSpec { Id = Medkit, Class = "heal_tool", Use = "ally", Effects = ["heal", "revive"], Count = 0, CooldownS = Cooldown("medkit"),
                UseS = 1f, EffectS = medkit?.Duration ?? 8, HealShare = (medkit?.Percent ?? 100) / 100f, ReachM = 2f },
            Thrown(Frag, "grenade_frag_green", frag, "blast"),
            Thrown(Smoke, "grenade_smoke_green", smoke, "smoke"),
            Thrown(Flash, "grenade_flash_green", flash, "blind"),
            Thrown(Gas, "grenade_gas_green", gas, "gas"),
            // Repair kit: held at a structure; uses every 0.5 s [data]; reach [guess].
            new ItemSpec { Id = RepairKit, Class = "repair_tool", Use = "structure", Effects = ["repair"], Count = 0, CooldownS = Cooldown("repairkit"), ReachM = 2f },
            // Launchers: at people too, not just vehicles (the owner, 2026-11-22). Reload [guess].
            new ItemSpec { Id = Rocket, Class = "launcher", Use = "aim_fire", Effects = ["blast"], Count = Count("smaw_dumb", 3), ProjectileMS = rocket?.LaunchVelocity ?? 80,
                BlastM = rocket?.FullDamageRadius ?? 5, BlastHalfM = rocket?.HalfDamageRadius ?? 2, Targets = ["person", "vehicle", "structure"], ReloadS = 3f },
            new ItemSpec { Id = GuidedRocket, Class = "launcher", Use = "aim_fire", Effects = ["blast"], Count = Count("smaw", 3), ProjectileMS = guided?.LaunchVelocity ?? 60,
                BlastM = guided?.FullDamageRadius ?? 5, BlastHalfM = guided?.HalfDamageRadius ?? 2, Targets = ["person", "vehicle", "structure"], ReloadS = 3f },
            new ItemSpec { Id = Claymore, Class = "deployable", Use = "place", Effects = ["blast"], Count = Count("claymore_mine_green", 2), MaxPlaced = 2,
                BlastM = claymore?.FullDamageRadius ?? 15, BlastHalfM = claymore?.HalfDamageRadius ?? 8, UseS = 2.5f, ReachM = 1.5f, Targets = ["person"] },
            new ItemSpec { Id = AntiTankMine, Class = "deployable", Use = "place", Effects = ["blast"], Count = Count("anti_tank_mine_green", 3), MaxPlaced = 3,
                BlastM = mine?.FullDamageRadius ?? 7, BlastHalfM = mine?.HalfDamageRadius ?? 5, UseS = 2.5f, ReachM = 1.5f, Targets = ["vehicle"] },
            // Passive gear, numbers from passive_items.lua [data]: the motion tracker sees movers within 20 m; the
            // acoustic locator hears gunshots 15 m further than the plain ear (read as 40 + 15 m [guess]); the
            // explosive detector shows mines within 12 m (people not: targets left empty); the jammer covers
            // its squadmates within 15 m (squadmate_range, read as its reach [guess]).
            new ItemSpec { Id = MotionTracker, Class = "", Use = "passive", Effects = ["reveal"], ReachM = 20f, Targets = ["person"] },
            new ItemSpec { Id = AcousticLocator, Class = "", Use = "passive", Effects = ["reveal"], ReachM = 55f, Targets = ["person"] },
            new ItemSpec { Id = ExplosiveDetector, Class = "", Use = "passive", Effects = ["reveal"], ReachM = 12f, Targets = [] },
            new ItemSpec { Id = SatelliteJammer, Class = "", Use = "passive", Effects = ["jam"], ReachM = 15f },
            // A resupply point (BotSupply.cs): a ring of crates usable from any side, 8-18 m reach; a bot stands within 0.7 of this of the middle.
            new ItemSpec { Id = SupplyPoint, Class = "", Effects = ["resupply"], AreaM = 7f },
        ];
    }

    /// <summary>
    /// A MAG loadout as a choice option: its gun's class, then the gear in
    /// its Heavy, Gear1 and Gear2 slots, in that order (the order of the
    /// cooldown bytes). <paramref name="canRevive"/> false marks a medkit
    /// that cannot revive (no Resuscitation skill).
    /// </summary>
    public static ChoiceOption Option(MagLoadout loadout, Items items, string label, bool canRevive)
    {
        List<int> ids = [];
        if (ManifestId(items.Find(loadout.Items[PrimarySlot]), items) is { } gun)
            ids.Add(gun);
        foreach (int slot in GearSlots)
            if (ManifestId(items.Find(loadout.Items[slot]), items) is { } gear && gear >= FirstAid)
                ids.Add(gear);
        return new ChoiceOption { Items = ids, Label = label, Without = !canRevive && ids.Contains(Medkit) ? ["revive"] : null };
    }

    /// <summary>
    /// The bot kits beyond the class's three defaults: a medic and an
    /// engineer, built from the rifleman's kit [guess at the builds, from
    /// the wiki's Field Support]. From level 16 (the flashbang's armory
    /// level [data]) the engineer carries a flashbang instead of the frag,
    /// so bots have flashes to throw (the owner's test, 2026-11-23).
    /// </summary>
    public static (MagLoadout Medic, MagLoadout Engineer) FieldSupport(IReadOnlyList<ushort[]> defaults, Items items, int level = 0)
    {
        ushort[] rifleman = defaults[0];
        ushort smoke = defaults.Count > 1 ? defaults[1][4] : MagLoadout.Empty;
        ushort frag = rifleman[4];
        if (level >= FlashLevel && items.Find(frag)?.Name is { } fragName && items.FindByName(fragName.Replace("frag", "flash"))?.Id is int flash)
            frag = (ushort)flash;
        ushort medkit = (ushort)(items.FindByName("medkit")?.Id ?? MagLoadout.Empty);
        ushort repair = (ushort)(items.FindByName("repairkit")?.Id ?? MagLoadout.Empty);
        MagLoadout medic = new() { Items = [.. rifleman] }, engineer = new() { Items = [.. rifleman] };
        medic.Items[4] = medkit;
        medic.Items[5] = smoke;
        engineer.Items[4] = repair;
        engineer.Items[5] = frag;
        return (medic, engineer);
    }

    /// <summary>
    /// The heavy kit's empty Gear2 slot takes passive gear once the armory
    /// allows it (2026-12-10): the satellite jammer from level 40, the
    /// explosive detector from 30, the acoustic locator from 6 [data: armory
    /// levels]. Which of them a heavy carries is a [guess]; people's kits
    /// varied. A kit whose slot is taken is left as it is.
    /// </summary>
    public static MagLoadout HeavyWithSensor(ushort[] heavy, Items items, int level)
    {
        MagLoadout kit = new() { Items = [.. heavy] };
        if (kit.Items.Length <= 5 || kit.Items[5] != MagLoadout.Empty)
            return kit;
        string? name = level >= JammerLevel ? "satellite_jammer" : level >= DetectorLevel ? "explosive_detector" : level >= LocatorLevel ? "acoustic_locator" : null;
        if (name is not null && items.FindByName(name)?.Id is int id)
            kit.Items[5] = (ushort)id;
        return kit;
    }

    /// <summary>Armory levels of the passive gear in 2.12 [data].</summary>
    public const int LocatorLevel = 6, DetectorLevel = 30, JammerLevel = 40;

    /// <summary>The level the medkit unlocks at in 2.12's armory (armory.zpr, level 3 for every PMC [data]).</summary>
    public const int MedkitLevel = 3;

    /// <summary>The level the flashbang unlocks at in 2.12's armory (16 [data]).</summary>
    public const int FlashLevel = 16;
}

/// <summary>One gear item a bot carries this life: its manifest id, its ItemSlot in the carried loadout, uses left (-1 no limit) and when it is next ready.</summary>
internal struct BotGearItem
{
    public int Id;
    public byte ItemSlot;
    public int Left;
    public uint ReadyAt;
    public ItemSpec Spec;
}
