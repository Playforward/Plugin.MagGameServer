namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Switches for what the server tells the clients that no client has yet
/// been seen to take. On 2026-12-01 09:07 the owner's client froze as it
/// entered an Interdiction match, the first with these three. With all three
/// off, the next match loaded (owner, 2026-12-01); they are switched back on
/// one or two at a time until the one that froze it is found.
/// </summary>
internal static class ClientSwitches
{
    /// <summary>
    /// A leader's ability running, in the squad's or platoon's ability slot and
    /// activeTypesMask (<c>Announce</c>). Off again 2026-12-03: in two
    /// Domination matches the person's client froze as a bot called cluster
    /// bombs (01:06:25.869 announce, last movement 01:06:25.886; and 00:55:29,
    /// map open), once from the person's own team and once from the other.
    /// Something in the slot data, or announcing an ability the level's script
    /// had switched off for that side, is wrong for the client [guess].
    /// On again 2026-12-04, on trial (the owner: "start perks and leadership
    /// bombs"): both freezes were cluster bombs while the caller's AA battery
    /// stood, an ability the level's script had switched off for that side,
    /// and the server now refuses those (<c>ScriptAllows</c>, 2026-12-03). Every
    /// announcement is logged in full. Off again if a client freezes.
    /// </summary>
    public static bool AbilitySlots = true;

    /// <summary>
    /// The aircraft abilities among them (cluster bombs, precision strike,
    /// recon UAV, strafing run). Off 2026-12-04: telling a client of cluster
    /// bombs crashed it (lv2 dump: data storage fault at 0x45750, DAR 0x1a,
    /// r3 = 0), with the caller's AA down, so not the script's switch.
    /// </summary>
    public static bool AircraftStrikes = true; // on again 2026-12-04: not aircraft (see SquadsCreatedOnce)

    /// <summary>Announcing an ability to its own side's clients. Off 2026-12-04: the crashes all came with an own-side announcement (see SendAbility).</summary>
    public static bool OwnTeamAbilities = true; // on again 2026-12-04: an enemy squad's mortar crashed too; the platoon leader's squad was the cause

    /// <summary>
    /// A squad's active and owner go to a client only the first time that
    /// client is sent the squad (as platoons, companies and characters already
    /// are), and a squad's ability is not announced to a client on which the
    /// squad's platoon object was created first, or not at all. On 2026-12-04
    /// for the strike crash (lv2 dumps: 0x45750 reading a null platoon entity
    /// at GameSquad+0x14a): the client fills that handle only in
    /// MagClientPlatoon's init (0x762c8 → 0x7582c → 0x79854 → SetOwner
    /// 0x45318), once per platoon entity, for the squads whose entity exists
    /// then; every squad update with active set re-created the squad's entity
    /// (2.12 DeMarshalPacket 0x140a6c) and emptied it [C: the code path; the
    /// crash pattern fits, live proof pending]. Off: the old behaviour (active
    /// every time, and the platoon leader's squad not announced).
    /// </summary>
    public static bool SquadsCreatedOnce = true;

    /// <summary>
    /// At a client's claim (its first ClientReady, still on the joining
    /// screen) every squad of the game is created there, then every platoon
    /// and company, instead of each one when it first gets a player. Zipper's
    /// server creates all squads at once ("SimSquad::CreateSquads(): creating
    /// squads for team %d / platoon %d", 1.00 strings), so a retail client has
    /// them all from its first replication. The client's platoons are level
    /// objects (PlatoonProperties: "Check the level's Magellan properties for a
    /// faulty or duplicate ID"), and MagClientPlatoon::LevelLoaded (2.12
    /// 0x762c8, vtable slot 4, its only caller) is the only code that gives a
    /// squad's strike callout its platoon, for the squad entities that exist
    /// at that moment (0x7582c → 0x79854 → SetOwner 0x45318) [C]. Squad 20 was
    /// first sent while the owner's client was loading (2026-12-11 23:07:45,
    /// between ClientReady 0680 at 37.6 and ClientEnterGame at 55.7), had no
    /// platoon, and crashed it when its ability was announced (0x45750) [C:
    /// the crash; guess: that a squad first created during GameState_Loading
    /// misses its platoon's LevelLoaded]. With every unit created at the
    /// claim, nothing is created later, during loading or after.
    /// </summary>
    public static bool AllSquadsAtClaim = true;

    /// <summary>NetDataMagInfo (level, specialty, head, voice, badge) and the skills with the character's create.</summary>
    public static bool SoldierInfo = true;

    /// <summary>
    /// The inherited leadership level (2.12 character field 20) as members come
    /// near or leave their leaders. Off again: with it on, the owner's soldier
    /// showed the platoon leader's icon near a platoon leader that was a bot
    /// (live, 2026-12-01 09:27), so the client reads the field as the
    /// soldier's own leadership rank, or as more than the perks [guess].
    /// </summary>
    public static bool LeadershipAura = false;
}
