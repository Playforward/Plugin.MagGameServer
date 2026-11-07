namespace Plugin.MagGameServer.Protocol;

/// <summary>
/// NetObjectGameState (factory 0xfccc60, 0x2c0 bytes; fields registered by
/// the base NetObject at 0x18a51c, then by its own slot 5 at 0x44e5a0). The
/// replicated fields in wire order, with their offsets in the object:
/// <list type="number">
/// <item>bool active (+0x8; value at +0x21). Setting it on an inactive object activates it (DeMarshalPacket, 0x18604c).</item>
/// <item>u16 owner (+0x38), default <see cref="FieldUpdateHeader.ServerPeer"/>.</item>
/// <item>u8 (+0xfc), unknown.</item>
/// <item>bitset&lt;128&gt; (+0x12c), unknown.</item>
/// <item>u16 phase (+0x17c; value at +0x196): the client's loader waits for 2 (0x4dac6c).</item>
/// <item>u32 (+0x1b0), u32 (+0x220), u32 (+0x1e8), u32 (+0x258): the next spawn wave's time, registered in a loop over the two teams, each with user class 0 then 1 (+0x1b0 + team * 0x38, +0x220 + team * 0x38). See <see cref="NextSpawnTime"/>.</item>
/// <item>u8 (+0x290): the global flags, bit n for flag n (kGF_PulseClock 0). Game_SetGlobalFlag (1.00 Lua binding 0x7beee0) sets them through the net object's 0x43dffc, which ORs or clears 1 &lt;&lt; flag in this field [C]. See <see cref="GlobalFlags"/>.</item>
/// </list>
/// </summary>
/// <remarks>
/// Why phase 2 matters: while the client is in EnterGame, the game's loader
/// (0x4dac6c) sets the state's "okay" flag once the GameState array has a
/// live slot 0 whose u16 at +0x196 is 2. NetClientStateEnterGame::Update
/// (0x1d4258) then sends ClientEnterGame. What the other phases mean is not
/// known yet.
/// </remarks>
public sealed class GameStateObject
{
    public const ushort Index = 0;

    /// <summary>The phase the loading screen waits for, and the game's while it's played.</summary>
    public const ushort PhaseReady = 2;

    /// <summary>The end-of-game countdown: SimGameState::EndGame (1.00 0x7e644c) sets it, "setting state to GameStateEndOfGameCountdown" [C].</summary>
    public const ushort PhaseEndOfGameCountdown = 3;

    /// <summary>After the countdown (EndGameDelay): SimGameState::Update's "entering post game state" (0x7e6d74) [C].</summary>
    public const ushort PhasePostGame = 4;

    public bool Active { get; set; } = true;
    public ushort Owner { get; set; } = FieldUpdateHeader.ServerPeer;
    public ushort Phase { get; set; } = PhaseReady;

    /// <summary>
    /// The time of each team's next spawn wave on the game server's clock
    /// (ms), by spawn manager user class [class, team]; null leaves a field
    /// unchanged. The server's SetNextSpawnTime (0x853b00) writes user class 0
    /// through the GameState's slot 0x58 and class 1 through slot 0x5c [C].
    /// The client's spawn screen counts down to class 0's time for the local
    /// player's team (TeamRespawnTimer 0x556b7c, via the entity's copy at
    /// +0x80, filled from +0x1cc + team * 0x38 by 0x436930) [C]. What user
    /// class 1 spawns is not known (vehicles? [guess]).
    /// </summary>
    public uint?[,] NextSpawnTime { get; } = new uint?[2, TeamSlotsMax];

    /// <summary>The most teams any build's object has.</summary>
    private const int TeamSlotsMax = 3;

    /// <summary>The teams the build's object registers wave times for: 2 in 1.00, 3 in 2.12 (loop 0x3d058c) [C], the same as its character info's team range.</summary>
    public int TeamSlots { get; init; } = 2;

    /// <summary>The global flags (<see cref="Battle.GameScore.GlobalFlags"/>); null leaves the field unchanged.</summary>
    public byte? GlobalFlags { get; set; }

    /// <summary>Writes the fields; <paramref name="activate"/> includes the active flag, which re-creates the object if sent again.</summary>
    public void Write(FieldWriter fields, bool activate)
    {
        if (activate)
            fields.Bool(Active);
        else
            fields.Unchanged();
        fields.U16(Owner);
        fields.Unchanged();           // u8 +0xfc
        fields.Unchanged();           // bitset<128> +0x12c
        fields.U16(Phase);
        for (int team = 0; team < TeamSlots; team++)
        {
            for (int userClass = 0; userClass < 2; userClass++)
            {
                if (NextSpawnTime[userClass, team] is { } time)
                    fields.U32(time);
                else
                    fields.Unchanged();
            }
        }
        if (GlobalFlags is { } flags)
            fields.U8(flags);         // u8 +0x290
        else
            fields.Unchanged();
    }
}
