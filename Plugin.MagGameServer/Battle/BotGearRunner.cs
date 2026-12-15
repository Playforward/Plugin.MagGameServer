using System.Numerics;
using BotBrain.Protocol;
using Plugin.Medius.Extensions.Mag;

namespace Plugin.MagGameServer.Battle;

internal sealed partial class BotGame
{
    internal const float EmplacementRepairHeight = 6f;

    private void Interact(Bot bot, uint now)
    {
        if (_objectives is not { Any: true })
            return;
        bool holding = (bot.Held & BitInteract) != 0;
        BotObjectives.Entry? near = holding ? _objectives.Near(BotMath.ToMag(bot.Position, bot.Height))
            ?? _objectives.Near(BotMath.ToMag(bot.Position, bot.Height), repairs: true) : null;
        if (bot.Working is { } working)
        {
            if (holding && near == working)
                return;
            LetGo(bot);
        }
        if (near is null || unchecked((int)(now - bot.WorkRefusedUntil)) < 0)
            return;
        bot.Working = near;
        bot.WorkRefusedUntil = now + 1000;
        _work.Add((bot, near, true));
    }

    private void Repair(Bot bot, uint now)
    {
        if ((bot.Held & BitUseItem) == 0)
            return;
        int k = bot.Gear.FindIndex(g => g.Spec.Effects?.Contains("repair") == true);
        if (k < 0 || unchecked((int)(now - bot.Gear[k].ReadyAt)) < 0)
            return;
        Vector3 feet = BotMath.ToMag(bot.Position, bot.Height);
        ObjectiveRun? structure = _objectives?.Near(feet, repairs: true) is { } near && near.Owner == bot.Seat.Team && near.Progress < 1f ? near.Run : null;
        VehicleRun? vehicle = structure is null ? RepairableVehicle(bot, feet) : null;
        if (structure is null && vehicle is null)
            return;
        BotGearItem kit = bot.Gear[k];
        kit.ReadyAt = now + (uint)Math.Max(100, kit.Spec.CooldownS * 1000);
        bot.Gear[k] = kit;
        bot.BusyUntil = Math.Max(bot.BusyUntil, now + 600);
        bot.HandSlot = kit.ItemSlot;
        if (structure is not null)
            _repairUses.Add((bot, structure));
        else
            _vehicleRepairs.Add((bot, vehicle!));
    }

    private VehicleRun? RepairableVehicle(Bot bot, Vector3 feet)
    {
        VehicleRun? best = null;
        float bestDistance = float.MaxValue;
        foreach (VehicleSnapshot v in _vehicleSnapshots)
        {
            if (v.Destroyed || v.Team != bot.Seat.Team || v.Health >= v.MaxHealth)
                continue;
            Vector3 at = v.MagPosition.ToVector();
            float reach = (v.IsStationary ? BotTurret.EmplacementReach : BotTurret.GroundReach) + 0.5f;
            float d = MathF.Sqrt((at.X - feet.X) * (at.X - feet.X) + (at.Z - feet.Z) * (at.Z - feet.Z));
            float up = v.IsStationary ? EmplacementRepairHeight : 4f;
            if (d <= reach && MathF.Abs(at.Y - feet.Y) < up && d < bestDistance)
            {
                bestDistance = d;
                best = v.Vehicle;
            }
        }
        return best;
    }

    private void LetGo(Bot bot)
    {
        if (bot.Working is { } working)
            _work.Add((bot, working, false));
        bot.Working = null;
    }

    private void DoWork()
    {
        (Bot Bot, BotObjectives.Entry Entry, bool Start)[] work;
        lock (_gate)
        {
            if (_work.Count == 0)
                return;
            work = [.. _work];
            _work.Clear();
        }
        foreach ((Bot bot, BotObjectives.Entry entry, bool start) in work)
        {
            if (!start)
                _host.BotLetGo(bot.Seat, entry.Run);
            else if (!_host.BotWork(bot.Seat, entry.Run))
            {
                lock (_gate)
                {
                    if (bot.Working == entry)
                        bot.Working = null;
                }
            }
        }
    }

    private bool Launcher(Bot bot)
    {
        if (bot.LauncherSlot < 0)
            return false;
        uint now = _host.Now;
        if (unchecked((int)(now - bot.LauncherUntil)) >= 0)
        {
            bot.LauncherSlot = -1;
            return false;
        }
        int k = bot.Gear.FindIndex(g => g.ItemSlot == bot.LauncherSlot);
        if ((bot.Held & BitFire) == 0 || bot.LauncherFired || unchecked((int)(now - bot.LauncherRaisedAt)) < 600 || k < 0 || bot.Gear[k].Left == 0)
            return true;
        BotGearItem item = bot.Gear[k];
        if (item.Left > 0)
            item.Left--;
        item.ReadyAt = now + (uint)(Math.Max(item.Spec.ReloadS, 3f) * 1000);
        bot.Gear[k] = item;
        bot.LauncherFired = true;
        bot.LauncherUntil = now + 1000;
        bot.BusyUntil = bot.LauncherUntil;
        Vector2 flat = new(MathF.Cos(bot.Yaw) * MathF.Cos(bot.Pitch), MathF.Sin(bot.Yaw) * MathF.Cos(bot.Pitch));
        Vector3 hand = BotMath.ToMag(bot.Position, bot.Height + EyeHeight);
        Vector3 along = BotMath.ToMag(bot.Position + flat * 10f, bot.Height + EyeHeight + MathF.Sin(bot.Pitch) * 10f);
        _launches.Add((bot, (byte)bot.LauncherSlot, hand, along));
        return true;
    }

    private List<ItemSpec> ManifestItems()
    {
        List<ItemSpec> items = BotGear.Manifest(_data!, Magazine);
        _gearSpecs = items.Where(i => i.Use is not null).ToDictionary(i => i.Id);
        return items;
    }

    private ChoiceMessage Offer(Bot bot)
    {
        MagReservation seat = bot.Seat;
        MagCharacter? soldier = seat.Character;
        IReadOnlyList<ushort[]> defaults = _host.DefaultKits(soldier?.Faction ?? 0);
        bool canRevive = seat.Modifier("kCharModResuscitatePercent") > 0;
        List<ChoiceOption> options = [];
        List<int> indexes = [];
        for (int i = 0; i < 5; i++)
        {
            MagLoadout? own = soldier is not null && i < soldier.Loadouts.Length ? soldier.Loadouts[i] : null;
            MagLoadout loadout = own is not null && own.Items.Any(item => item != MagLoadout.Empty) ? own
                : i < defaults.Count ? new MagLoadout { Items = [.. defaults[i]] } : new MagLoadout();
            if (loadout.Items.All(item => item == MagLoadout.Empty))
                continue;
            // Named by what it carries (the soldier's own build), not by the default kits' roles.
            ChoiceOption option = BotGear.Option(loadout, _data!.Items, BotGear.LabelOf(loadout, _data.Items), canRevive);
            // (No level filter here any more: every saved loadout has passed MagLoadoutValidator,
            // which holds the medkit back until the armory's level and its purchase.)
            options.Add(option);
            indexes.Add(i);
        }
        bot.OfferedLoadouts = [.. indexes];
        int current = indexes.IndexOf(seat.SelectedLoadout ?? soldier?.LastUsedLoadout ?? 0);
        return new ChoiceMessage { Slot = bot.Slot, Kind = "loadout", Options = options, Current = current };
    }

    private void SendChoices()
    {
        ChoiceMessage[] choices;
        PhaseMessage[] phases;
        Bot[] giveUps;
        PlayerInfo[] players;
        lock (_gate)
        {
            choices = [.. _choices];
            _choices.Clear();
            phases = [.. _phases];
            _phases.Clear();
            giveUps = [.. _giveUps];
            _giveUps.Clear();
            players = [.. _pendingPlayers];
            _pendingPlayers.Clear();
        }
        if (players.Length > 0)
            _attach?.SendPlayers(new PlayersMessage { Players = [.. players] });
        foreach (ChoiceMessage choice in choices)
            _attach?.SendChoice(choice);
        foreach (PhaseMessage phase in phases)
            _attach?.SendPhase(phase);
        foreach (Bot bot in giveUps)
            _host.BotGiveUp(bot.Seat);
    }

    internal void Equip(Bot bot)
    {
        bot.Gear.Clear();
        bot.BusyUntil = 0;
        bot.HandSlot = -1;
        bot.SentHandSlot = -1;
        GameData? data = _data ?? _host.Data;
        if (bot.Seat.Carried is not { } carried || data is null)
            return;
        if (_gearSpecs.Count == 0)
            _gearSpecs = BotGear.Manifest(data, Magazine).Where(i => i.Use is not null).ToDictionary(i => i.Id);
        foreach (int slot in BotGear.GearSlots)
        {
            if (slot >= carried.Items.Length || BotGear.ManifestId(data.Items.Find(carried.Items[slot]), data.Items) is not { } id
                || !_gearSpecs.TryGetValue(id, out ItemSpec? spec))
                continue;
            bot.Gear.Add(new BotGearItem { Id = id, ItemSlot = (byte)slot, Left = spec.Count > 0 ? spec.Count : -1, Spec = spec });
        }
    }

    private static ulong Cooldowns(Bot bot, uint now)
    {
        ulong bytes = 0;
        for (int i = 0; i < bot.Gear.Count && i < 8; i++)
        {
            BotGearItem g = bot.Gear[i];
            int wait = unchecked((int)(g.ReadyAt - now));
            ulong b = g.Left == 0 ? 255UL : (ulong)Math.Clamp((wait + 99) / 100, 0, 254);
            bytes |= b << (8 * i);
        }
        return bytes;
    }

    internal void DoGear()
    {
        (Bot Bot, CommandRecord Command)[] uses;
        lock (_gate)
        {
            if (_uses.Count == 0)
                return;
            uses = [.. _uses];
            _uses.Clear();
        }
        uint now = _host.Now;
        foreach ((Bot bot, CommandRecord command) in uses)
        {
            MagReservation seat = bot.Seat;
            BotGearItem item;
            MagReservation? patient;
            bool revive, throwing, placing;
            Vector3 hand = default, target = default, placeAt = default;
            float placeYaw = 0;
            lock (_gate)
            {
                int k = bot.Gear.FindIndex(g => g.Id == command.Id);
                patient = command.TargetEntity == EntityId(seat) ? seat
                    : _game.Seats.FirstOrDefault(s => s.CharacterCreated && EntityId(s) == command.TargetEntity);
                ItemSpec? spec = k >= 0 ? bot.Gear[k].Spec : null;
                throwing = spec?.Use == "throw" && float.IsFinite(command.X);
                placing = spec?.Use == "place" && float.IsFinite(command.X) && float.IsFinite(command.Y);
                if (spec?.Use == "aim_fire" && !float.IsFinite(command.X))
                {
                    if (k >= 0 && _host.BotThrowsVisible && seat.Alive && !seat.Incapacitated && !bot.Parachuting && bot.Gear[k].Left != 0
                        && unchecked((int)(now - bot.Gear[k].ReadyAt)) >= 0)
                    {
                        bot.LauncherSlot = bot.Gear[k].ItemSlot;
                        bot.LauncherRaisedAt = now;
                        bot.LauncherUntil = now + 6000;
                        bot.LauncherFired = false;
                        bot.HandSlot = bot.LauncherSlot;
                        bot.BusyUntil = bot.LauncherUntil;
                    }
                    continue;
                }
                if (throwing)
                {
                    hand = BotMath.ToMag(bot.Position, bot.Height + 1.5f);
                    target = BotMath.ToMag(new Vector2(command.X, command.Y), command.Z);
                }
                else if (placing)
                {
                    float z = float.IsFinite(command.Z) ? command.Z : bot.Height;
                    placeAt = BotMath.ToMag(new Vector2(command.X, command.Y), z);
                    placeYaw = bot.Yaw;
                }
                bool inPlaceReach = !placing || Vector2.Distance(bot.Position, new Vector2(command.X, command.Y)) <= MathF.Max(1f, spec!.ReachM) + 0.5f;
                revive = patient is not null && patient != seat && patient.Incapacitated && spec?.Effects?.Contains("revive") == true;
                bool heal = patient is not null && patient.Alive && !patient.Incapacitated && spec?.Effects?.Contains("heal") == true
                    && (patient == seat || spec.Use == "ally");
                string? refused = !seat.Alive || seat.Incapacitated || bot.Parachuting ? "not able"
                    : k < 0 ? "not carried"
                    : bot.Gear[k].Left == 0 ? "none left"
                    : unchecked((int)(now - bot.Gear[k].ReadyAt)) < 0 ? "cooling down"
                    : unchecked((int)(now - bot.BusyUntil)) < 0 ? "hands busy"
                    : throwing && !_host.BotThrowsVisible ? "throws wait for projectiles other consoles can see (MagSettings.ReplicateProjectiles, E0b)"
                    : !(revive || heal || throwing || placing) ? "not built yet, or no one to use it on"
                    : !inPlaceReach ? "out of reach"
                    : !throwing && !placing && patient != seat && patient!.Team != seat.Team ? "not a teammate"
                    : !throwing && !placing && patient != seat && !InReach(bot, patient!, spec!) ? "out of reach or out of sight"
                    : null;
                if (refused is not null)
                {
                    Log.Debug("[mag/bots] game {Game}: {Name}'s use of item {Item} refused: {Reason}", _game.Id, seat.AccountName, command.Id, refused);
                    continue;
                }
                item = bot.Gear[k];
                if (item.Left > 0)
                    item.Left--;
                item.ReadyAt = now + (uint)(item.Spec.CooldownS * 1000);
                bot.Gear[k] = item;
                bot.BusyUntil = now + (uint)(Math.Max(item.Spec.UseS, 0.3f) * 1000);
                bot.HandSlot = item.ItemSlot;
            }
            if (throwing)
                _host.BotThrow(seat, item.ItemSlot, hand, target);
            else if (placing)
                _host.BotPlaceMine(seat, item.ItemSlot, placeAt, placeYaw, item.Spec.MaxPlaced);
            else if (revive)
                _host.BotRevive(seat, patient!);
            else
                _host.BotHeal(seat, patient!, item.ItemSlot);
        }
    }

    private void DoLaunches()
    {
        (Bot Bot, byte Slot, Vector3 Hand, Vector3 Along)[] launches;
        lock (_gate)
        {
            if (_launches.Count == 0)
                return;
            launches = [.. _launches];
            _launches.Clear();
        }
        foreach ((Bot bot, byte slot, Vector3 hand, Vector3 along) in launches)
            _host.BotLaunch(bot.Seat, slot, hand, along);
    }

    private void DoRepairs()
    {
        (Bot Bot, ObjectiveRun Run)[] uses;
        (Bot Bot, VehicleRun Vehicle)[] vehicles;
        lock (_gate)
        {
            if (_repairUses.Count == 0 && _vehicleRepairs.Count == 0)
                return;
            uses = [.. _repairUses];
            _repairUses.Clear();
            vehicles = [.. _vehicleRepairs];
            _vehicleRepairs.Clear();
        }
        foreach ((Bot bot, ObjectiveRun run) in uses)
            _host.BotRepair(bot.Seat, run);
        foreach ((Bot bot, VehicleRun vehicle) in vehicles)
            _host.BotRepairVehicle(bot.Seat, vehicle);
    }

    private bool InReach(Bot bot, MagReservation patient, ItemSpec spec)
    {
        if (patient.Position is not { } at)
            return false;
        Vector3 p = BotMath.ToBrain(at);
        if (Vector2.Distance(bot.Position, new Vector2(p.X, p.Y)) > MathF.Max(1f, spec.ReachM) + 0.5f)
            return false;
        Vector3 eye = new(bot.Position, bot.Height + EyeHeight);
        return _map.LineOfSight(eye, p + new Vector3(0, 0, patient.Incapacitated ? 0.3f : 1.2f));
    }
}
