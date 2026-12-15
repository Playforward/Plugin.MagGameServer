using BotBrain.Core;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

/// <summary>Decoupled loadout/level/skill profile used by the server when seating a bot.</summary>
internal readonly record struct BotProfile(int Kit, int Level, uint[] Skills, byte UnspentSkillPoints, byte SkillSpecialty);

/// <summary>
/// Translates a wire <see cref="SeatTake"/> and <c>accountId</c> into a MAG soldier's kit, level, and skills
/// without coupling server seating to in-process <see cref="BrainServer"/> state.
/// </summary>
internal interface IBotPersonaSource
{
    BotProfile? BuildProfile(string? accountId, sbyte faction, MagSkillTable table, SeatTake? seatTake = null, int? levelOverride = null);
}

/// <summary>In-process adapter kept for test parity with compiled <see cref="BotBrain.Core.Persona"/> helpers.</summary>
internal sealed class InProcessBotPersonaSource : IBotPersonaSource
{
    public static readonly InProcessBotPersonaSource Instance = new();

    public BotProfile? BuildProfile(string? accountId, sbyte faction, MagSkillTable table, SeatTake? seatTake = null, int? levelOverride = null)
    {
        if (BotPersona.Of(accountId) is not { } persona)
            return null;
        int level = levelOverride is { } rl
            ? Math.Clamp(rl, 1, Math.Max(1, table.MaxLevel))
            : BotPersona.LevelOf(persona, table.MaxLevel);
        (uint[] skills, byte unspent) = BotPersona.BuySkills(persona, level, faction, table);
        byte specialty = table.SkillSpecialty(id => id < MagCharacter.SkillCount && (skills[id >> 5] & (1u << (id & 31))) != 0);
        return new BotProfile(BotPersona.KitOf(persona), level, skills, unspent, specialty);
    }
}

/// <summary>
/// Decoupled persona source reading game-agnostic wire hints (<see cref="SeatTake.Archetype"/>,
/// <see cref="SeatTake.Skill"/>, <see cref="SeatTake.Affinities"/>) with deterministic
/// seed fallback from <c>accountId</c>, using zero <see cref="BotBrain.Core"/> calls.
/// </summary>
internal sealed class WireBotPersonaSource : IBotPersonaSource
{
    public static readonly WireBotPersonaSource Instance = new();

    public BotProfile? BuildProfile(string? accountId, sbyte faction, MagSkillTable table, SeatTake? seatTake = null, int? levelOverride = null)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return null;
        ulong seed = HashAccountId(accountId);
        float u0 = UnitFloat(ref seed);
        float u1 = UnitFloat(ref seed);
        ulong levelState = seed ^ 0x424F544C564CUL;
        float g1 = Math.Max(UnitFloat(ref levelState), 1e-7f);
        float g2 = UnitFloat(ref levelState);
        float gauss = MathF.Sqrt(-2f * MathF.Log(g1)) * MathF.Cos(2f * MathF.PI * g2);

        int kit;
        if (!string.IsNullOrWhiteSpace(seatTake?.Archetype))
        {
            kit = seatTake.Archetype.ToLowerInvariant() switch
            {
                "camper" => 1,
                "menace" or "gearhead" => 2,
                _ => 0,
            };
        }
        else
        {
            kit = u0 < 0.16f ? 1 : u0 < 0.38f ? 2 : 0;
        }

        int level = levelOverride is { } lv
            ? Math.Clamp(lv, 1, Math.Max(1, table.MaxLevel))
            : seatTake?.Skill is { } skill
                ? Math.Clamp((int)Math.Round(35f + 13f * skill + 5f * gauss), 1, Math.Max(1, table.MaxLevel))
                : Math.Clamp((int)Math.Round(35f + 13f * gauss), 1, Math.Max(1, table.MaxLevel));

        bool medicMinded;
        bool engineerMinded;
        if (seatTake?.Affinities is { } aff)
        {
            medicMinded = aff.TryGetValue("medic", out float med) && med >= BotPersona.GearMinded;
            engineerMinded = aff.TryGetValue("engineer", out float eng) && eng >= BotPersona.GearMinded;
        }
        else if (!string.IsNullOrWhiteSpace(seatTake?.Archetype))
        {
            string arch = seatTake.Archetype.ToLowerInvariant();
            medicMinded = arch == "medic";
            engineerMinded = arch == "gearhead";
        }
        else
        {
            medicMinded = u1 < 0.30f;
            engineerMinded = u1 is >= 0.30f and < 0.60f;
        }

        (uint[] skills, byte unspent) = BotPersona.BuySkillsFromSeed(seed ^ 0x424F54534B4CUL, level, faction, table, medicMinded, engineerMinded);
        byte specialty = table.SkillSpecialty(id => id < MagCharacter.SkillCount && (skills[id >> 5] & (1u << (id & 31))) != 0);
        return new BotProfile(kit, level, skills, unspent, specialty);
    }

    private static ulong HashAccountId(string accountId)
    {
        ulong h = 1469598103934665603UL;
        foreach (char ch in accountId)
            h = (h ^ ch) * 1099511628211UL;
        return h == 0 ? 0x9E3779B97F4A7C15UL : h;
    }

    private static float UnitFloat(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        ulong z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 40) / 16777216f;
    }
}

/// <summary>
/// What a seated bot is, rebuilt from the persona the brain made for it: the
/// seat's account id carries the persona seed (<see cref="BotIds"/>), and
/// <see cref="Persona.Generate"/> is deterministic from the seed, so — the
/// brain and this body linking the same compiled BotBrain.Core in-process —
/// this is the very persona that drives the bot's hands. With an external
/// BrainHost the id still travels on the wire, but the body's BotBrain.Core
/// must then be the brain's version or the level and kit will not match its
/// play.
///
/// The level and the skills are the game's translation of the persona, not
/// brain behaviour: a mixed 2010-style lobby (mostly mid levels, a visible
/// minority of rookies, a few max-level veterans) tied to the persona's
/// <c>Skill</c>, and skill points spent like a player would have spent them.
/// Both shapes are the owner's [guess]es, marked where they are written.
/// </summary>
internal static class BotPersona
{
    /// <summary>
    /// The level curve [guess at the shape]: a 0-skill bot lands around 35
    /// (mid lobby), each point of Skill (−2..+2) is worth 13 levels, and
    /// Gaussian noise (σ 5, drawn from the persona's own stream below) spreads
    /// the bands — a −2-skill bot lands around 9, a +2-skill one clamps at the
    /// version's maximum.
    /// </summary>
    private const float LevelMean = 35f, LevelPerSkill = 13f, LevelNoiseSigma = 5f;

    /// <summary>A gear habit at least this strong decides the first skills bought (<see cref="BuySkills"/>) [guess].</summary>
    internal const float GearMinded = 0.3f;

    /// <summary>[guess] Skill points: 10 to start, one a level — a level-1 soldier has 11 to spend.</summary>
    private const int StartingPoints = 10;

    /// <summary>
    /// Streams of the bot's own, salted apart from each other and from
    /// Persona's ("BOTLVL", "BOTSKL"), so the level draw never shifts the
    /// skill draw and neither shifts anything inside Persona.Generate.
    /// </summary>
    private const ulong LevelSalt = 0x424F544C564CUL, SkillSalt = 0x424F54534B4CUL;

    /// <summary>
    /// The persona behind a bot's account id, or null when the id is not a
    /// bot's (a person, an older body's seat id, a future format): the caller
    /// seats a bare soldier, kit 0, level 1, no skills, as before this class.
    /// </summary>
    public static Persona? Of(string? accountId) =>
        BotIds.TryPersonaSeed(accountId, out ulong seed) ? Persona.Generate(seed) : null;

    /// <summary>
    /// The kit the persona's archetype carries: camper fights from far, so
    /// the marksman's kit (1); menace and gearhead lay down heavy fire, the
    /// machine-gunner's (2); everyone else the rifleman's (0). The brain already
    /// fights at archetype-shaped ranges, and the gun's real spread and refire
    /// come from WeaponSpread at the first shot — this index only picks which
    /// gun is in hand.
    /// </summary>
    public static int KitOf(Persona persona) => persona.Archetype switch
    {
        PlayArchetype.Camper => 1,
        PlayArchetype.Menace or PlayArchetype.Gearhead => 2,
        _ => 0,
    };

    /// <summary>The level of <paramref name="persona"/>'s soldier, 1 to the version's maximum (see <see cref="LevelMean"/>).</summary>
    public static int LevelOf(Persona persona, int maxLevel)
    {
        Rng rng = new(persona.Seed ^ LevelSalt);
        double level = LevelMean + LevelPerSkill * persona.Skill + LevelNoiseSigma * rng.Gaussian();
        return Math.Clamp((int)Math.Round(level), 1, Math.Max(1, maxLevel));
    }

    /// <summary>[guess] The skill points a level comes with: <see cref="StartingPoints"/> plus one a level.</summary>
    public static int PointsOf(int level) => StartingPoints + level;

    /// <summary>
    /// Buys the persona's skills with <see cref="PointsOf"/>'s points, the way
    /// a player would have clicked through the tree [guess at the rule — the
    /// real client checks tiers and prerequisites]: the faction-eligible
    /// skills of <paramref name="table"/> shuffled deterministically from the
    /// persona's own stream, then bought in that order while the points last
    /// (one that does not fit now is skipped — a cheaper one later in the list
    /// still fits). Returns the skill bitset for <see cref="MagCharacter.Skills"/>
    /// (word <c>id &gt;&gt; 5</c>, bit <c>id &amp; 31</c>) and the points left
    /// unspent for <see cref="MagCharacter.SkillPoints"/>.
    /// </summary>
    public static (uint[] Skills, byte Unspent) BuySkills(Persona persona, int level, sbyte faction, MagSkillTable table)
    {
        GearHabits habits = GearHabits.Of(persona);
        return BuySkillsFromSeed(persona.Seed ^ SkillSalt, level, faction, table,
            medicMinded: habits.Medic >= GearMinded, engineerMinded: habits.Engineer >= GearMinded);
    }

    internal static (uint[] Skills, byte Unspent) BuySkillsFromSeed(ulong seed, int level, sbyte faction, MagSkillTable table,
        bool medicMinded, bool engineerMinded)
    {
        List<MagSkill> eligible = [.. table.Skills.Where(s =>
            s.Id is >= 0 and < MagCharacter.SkillCount && MagSkillTable.IsAvailable(s, faction))];
        ulong state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        int NextInt(int upper)
        {
            state += 0x9E3779B97F4A7C15UL;
            ulong z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (int)(z % (uint)upper);
        }
        for (int i = eligible.Count - 1; i > 0; i--)
        {
            int j = NextInt(i + 1);
            (eligible[i], eligible[j]) = (eligible[j], eligible[i]);
        }
        int Priority(MagSkill s)
        {
            IReadOnlyDictionary<string, double> m = s.Factions.FirstOrDefault(f => f.Available)?.Modifiers ?? new Dictionary<string, double>();
            if (medicMinded && m.ContainsKey("kCharModResuscitatePercent"))
                return 0;
            if (medicMinded && m.ContainsKey("kCharModHealAmount"))
                return 1;
            if (engineerMinded && m.ContainsKey("kCharModRepairAmount"))
                return 1;
            return 2;
        }
        Dictionary<int, int> rank = eligible.ToDictionary(s => s.Id, Priority);
        foreach (MagSkill s in eligible.Where(s => rank[s.Id] < 2).ToList())
            for (int? parent = s.Parent; parent is { } p && rank.TryGetValue(p, out int r) && r > rank[s.Id];
                 parent = eligible.FirstOrDefault(e => e.Id == p)?.Parent)
                rank[p] = rank[s.Id];
        eligible = [.. eligible.Select((s, i) => (s, i)).OrderBy(x => rank[x.s.Id]).ThenBy(x => x.i).Select(x => x.s)];
        int points = PointsOf(level), spent = 0;
        uint[] bits = new uint[MagCharacter.SkillWords];
        foreach (MagSkill skill in eligible)
        {
            if (spent + skill.Cost > points)
                continue;
            bits[skill.Id >> 5] |= 1u << (skill.Id & 31);
            spent += skill.Cost;
        }
        return (bits, (byte)Math.Clamp(points - spent, 0, byte.MaxValue));
    }
}
