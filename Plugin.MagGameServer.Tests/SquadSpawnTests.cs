using Plugin.Medius.Extensions.Mag;
using Plugin.Medius.Extensions.Zipper;
using Plugin.MagGameServer.Battle;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Tests;

/// <summary>Each squad's spawn points, and the squad's spawn point field the deploy screen defaults to.</summary>
public sealed class SquadSpawnTests
{
    private static NetObjectTypes Types => GameData.For(MagClientVersion.Patch212).ObjectTypes;

    [Fact]
    public void Both_builds_have_four_platoons_of_four_squads_a_company()
    {
        foreach (MagClientVersion version in new[] { MagClientVersion.Retail, MagClientVersion.Patch212 })
        {
            NetObjectTypes types = GameData.For(version).ObjectTypes;
            Assert.Equal((16, 4, 4), (types.SquadsPerCompany, types.PlatoonsPerCompany, types.SquadsPerPlatoon));
        }
    }

    [Fact]
    public void Cosmodrome_squads_deploy_from_their_own_insertion_points()
    {
        Assert.Equal((ushort?)0, SquadSpawns.DefaultOf("mag_cosmodrome_final", 0, Types));     // attackers, squad 0
        Assert.Equal((ushort?)3, SquadSpawns.DefaultOf("mag_cosmodrome_final", 1, Types));
        Assert.Equal((ushort?)12, SquadSpawns.DefaultOf("mag_cosmodrome_final", 16, Types));   // defenders, squad 0
        Assert.Equal((ushort?)18, SquadSpawns.DefaultOf("mag_cosmodrome_final", 19, Types));
        Assert.Null(SquadSpawns.DefaultOf("mag_cosmodrome_final", 4, Types));                 // no second attacking platoon
        Assert.Equal(["Insertion", "Alternate", "Forward"], SquadSpawns.Of("mag_cosmodrome_final", 0, Types).Select(p => p.Category));
    }

    [Fact]
    public void A_squad_with_a_spawn_point_writes_all_member_slots_then_the_point()
    {
        ZipperBitWriter writer = new();
        new SquadObject { Index = 16, Members = [2], SpawnPoint = 12 }.Write(new FieldWriter(writer));
        ZipperBitReader reader = new(writer.ToArray());
        Assert.True(reader.ReadBool()); Assert.True(reader.ReadBool());                   // active
        Assert.True(reader.ReadBool()); Assert.Equal(FieldUpdateHeader.ServerPeer, reader.ReadU16());
        Assert.True(reader.ReadBool()); Assert.Equal(2, reader.ReadU16());                // member slot 0
        for (int slot = 1; slot < SquadObject.MemberSlots; slot++)
            Assert.False(reader.ReadBool());
        Assert.False(reader.ReadBool());                                                  // u16 +0x29c
        Assert.True(reader.ReadBool()); Assert.Equal(12, reader.ReadU16());               // spawn point
        Assert.True(reader.BitsLeft < 8);
    }

    [Fact]
    public void A_pick_of_the_other_team_falls_back_to_the_squad_point()
    {
        Assert.Equal(14, SpawnPoints.ForTeam("mag_cosmodrome_final", team: 1, picked: 0, fallback: 14));
        Assert.Equal(13, SpawnPoints.ForTeam("mag_cosmodrome_final", team: 1, picked: 13, fallback: 12));   // the squad's alternate point is kept
        Assert.Equal(12, SpawnPoints.ForTeam("mag_cosmodrome_final", team: 1, picked: 0, fallback: 2));     // a fallback of the wrong team is ignored
    }
}
