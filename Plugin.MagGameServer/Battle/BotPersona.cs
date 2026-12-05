using BotBrain.Core;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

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
    /// The kit the persona's style carries: overwatch fights from far, so the
    /// marksman's kit (1); anchor holds ground, the machine-gunner's (2);
    /// everyone else the rifleman's (0). The brain already fights at
    /// style-shaped ranges (phase 1b), and the gun's real spread and refire
    /// come from WeaponSpread at the first shot — this index only picks which
    /// gun is in hand.
    /// </summary>
    public static int KitOf(Persona persona) => persona.Style switch
    {
        "overwatch" => 1,
        "anchor" => 2,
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
        List<MagSkill> eligible = [.. table.Skills.Where(s =>
            s.Id is >= 0 and < MagCharacter.SkillCount && MagSkillTable.IsAvailable(s, faction))];
        Rng rng = new(persona.Seed ^ SkillSalt);
        for (int i = eligible.Count - 1; i > 0; i--) // Fisher–Yates, seeded
        {
            int j = rng.NextInt(i + 1);
            (eligible[i], eligible[j]) = (eligible[j], eligible[i]);
        }
        // Gear habits (BotBrain WO-v2-equipment): a medic at heart buys what
        // lets the medkit revive and heal better before anything else, an
        // engineer at heart the faster repair, as people building a Field
        // Support soldier did [wiki: "Nearly everyone who gets a Med-kit also
        // gets ... Resuscitate"]. The shuffle above is drawn the same either
        // way, so no other bot's skills move.
        GearHabits habits = GearHabits.Of(persona);
        int Priority(MagSkill s)
        {
            IReadOnlyDictionary<string, double> m = s.Factions.FirstOrDefault(f => f.Available)?.Modifiers ?? new Dictionary<string, double>();
            if (habits.Medic >= GearMinded && m.ContainsKey("kCharModResuscitatePercent"))
                return 0;
            if (habits.Medic >= GearMinded && m.ContainsKey("kCharModHealAmount"))
                return 1;
            if (habits.Engineer >= GearMinded && m.ContainsKey("kCharModRepairAmount"))
                return 1;
            return 2;
        }
        // A skill's parent comes with it (2.12's CanPurchaseSkill wants the parent owned, 0x6fa084 [C]).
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
