using MoonSharp.Interpreter;
using Serilog;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Runs a game's level scripts as the game's own server did: an objective
/// entering a state runs the level script object its &lt;State&gt;Script
/// names (<see cref="ObjectiveInfo.Scripts"/>), which calls a function of
/// one of the game's server Lua scripts (<c>scripts/objective_control/*.lua</c>,
/// loaded from the player's own extract, never shipped) with level objects
/// as parameters, at once or after its entry points' delays. The scripts
/// talk to the game through ZScript (<see cref="ZScriptFunctions"/>): they
/// read and set objective states (Sabotage locks A and B, opens the forward
/// spawns, enables C), set the score bleed (the clock) and the global flags.
/// </summary>
/// <remarks>
/// Each script file gets its own Lua state, as several define functions of
/// the same name. A ZScript name the server doesn't implement yet resolves
/// to a stand-in that logs the call (or, read as a constant, gives its own
/// name), so a script never stops on it. A state set by a script runs that
/// objective's own hook in turn, as the game's server would, up to
/// <see cref="MaxDepth"/> deep.
/// </remarks>
public sealed class ObjectiveScripting
{
    /// <summary>How deep scripts setting states that run scripts may go.</summary>
    public const int MaxDepth = 8;

    private const string Tag = "[mag/scripts]";

    private readonly string _level;
    private readonly string _scriptsDir;
    private readonly ObjectiveStates _states;
    private readonly IReadOnlyDictionary<string, ObjectiveRun> _byName;
    private readonly IReadOnlyDictionary<string, LevelScriptObject> _scriptObjects;
    private readonly IObjectiveScriptHost _host;
    private readonly Dictionary<string, Script?> _scripts = [];
    private readonly List<(uint Due, LevelScriptCall Call, string Caller)> _pending = [];
    private readonly HashSet<string> _warned = [];
    private readonly object _lock = new();
    private int _depth;

    public ObjectiveScripting(string level, string scriptsDir, ObjectiveStates states, IReadOnlyList<ObjectiveRun> objectives, IObjectiveScriptHost host)
    {
        _level = level;
        _scriptsDir = scriptsDir;
        _states = states;
        _host = host;
        _byName = objectives.Where(o => o.Info.Name is not null).ToDictionary(o => o.Info.Name!);
        _scriptObjects = LevelScriptTable.For(level);
    }

    private int _missionStarted;

    /// <summary>
    /// The mission starts: as SimObjective::OnMissionStart (1.00) "transitioning
    /// to %s state" moves each objective into its initial state, every one
    /// not left Inactive ("leaving in inactive state") runs its hook for
    /// that state, in index order [C: strings; the order is a guess]. On
    /// Sabotage the uplinks start Deactivated, whose hook sets the clock
    /// running. False if it had already started.
    /// </summary>
    public bool StartMission(IEnumerable<ObjectiveRun> objectives, uint now)
    {
        if (Interlocked.Exchange(ref _missionStarted, 1) != 0)
            return false;
        Log.Information("{Tag} {Level}: the mission starts", Tag, _level);
        foreach (ObjectiveRun run in objectives)
            if (run.State != _states.Inactive)
                Entered(run, now);
        return true;
    }

    /// <summary><paramref name="run"/> has just entered its current state: runs the script object its hook for that state names.</summary>
    public void Entered(ObjectiveRun run, uint now)
    {
        string state = _states.NameOf(run.State);
        if (!run.Info.Scripts.TryGetValue(state, out string? scriptObject))
            return;
        Trigger(scriptObject, run.Info.Name ?? run.Info.ToString(), $"{run.Info} entered {state}", now);
    }

    /// <summary>Runs the delayed calls that are due.</summary>
    public void RunDue(uint now)
    {
        List<(uint Due, LevelScriptCall Call, string Caller)> due;
        lock (_lock)
        {
            due = _pending.Where(p => (int)(now - p.Due) >= 0).ToList();
            _pending.RemoveAll(p => (int)(now - p.Due) >= 0);
        }
        foreach ((_, LevelScriptCall call, string caller) in due)
            Call(call, caller, "its delay ran out");
    }

    private void Trigger(string scriptObject, string caller, string why, uint now)
    {
        if (!_scriptObjects.TryGetValue(scriptObject, out LevelScriptObject? target))
        {
            WarnOnce($"object:{scriptObject}", "{Tag} {Level}: {Why}, but its script object {Object} isn't in the level's table", why, scriptObject);
            return;
        }
        foreach (LevelScriptCall call in target.Calls())
        {
            if (call.TimeDelayMs > 0)
            {
                lock (_lock)
                    _pending.Add((now + (uint)call.TimeDelayMs, call, caller));
                Log.Information("{Tag} {Level}: {Why}: {Call} in {Delay} ms", Tag, _level, why, call, call.TimeDelayMs);
            }
            else
            {
                Call(call, caller, why);
            }
        }
    }

    private void Call(LevelScriptCall call, string caller, string why)
    {
        if (call.Script is null || call.Function is null)
            return;
        lock (_lock)
        {
            if (_depth >= MaxDepth)
            {
                Log.Warning("{Tag} {Level}: not running {Call} ({Why}): scripts already {Depth} deep", Tag, _level, call, why, _depth);
                return;
            }
            if (ScriptFor(call.Script) is not { } script)
                return;
            DynValue function = script.Globals.Get(call.Function);
            if (function.Type != DataType.Function)
            {
                WarnOnce($"function:{call.Script}:{call.Function}", "{Tag} {Level}: {Script} has no function {Function}", call.Script, call.Function);
                return;
            }
            Log.Information("{Tag} {Level}: {Why}: running {Call}", Tag, _level, why, call);
            ((Table)script.Globals["ZScript"])["Caller"] = caller;
            _depth++;
            try
            {
                script.Call(function, [.. call.Params.Select(p => p.Object is { } name ? DynValue.NewString(name) : DynValue.NewNumber(p.Number))]);
            }
            catch (InterpreterException exception)
            {
                Log.Error("{Tag} {Level}: {Call} failed: {Message}", Tag, _level, call, exception.DecoratedMessage ?? exception.Message);
            }
            finally
            {
                _depth--;
            }
        }
    }

    /// <summary>The Lua state of one script file, loaded on first use; null (warned once) when it can't be read.</summary>
    private Script? ScriptFor(string file)
    {
        if (_scripts.TryGetValue(file, out Script? cached))
            return cached;
        string path = Path.Combine(_scriptsDir, file.Replace('/', Path.DirectorySeparatorChar));
        Script? script = null;
        if (!File.Exists(path))
        {
            Log.Warning("{Tag} {Level}: {Path} not found; set GameScripts to the game's run/mag/ps3/scripts folder from your disc", Tag, _level, Path.GetFullPath(path));
        }
        else
        {
            script = new Script(CoreModules.Preset_SoftSandbox);
            script.Globals["ZScript"] = new ZScriptFunctions(script, this).Table;
            try
            {
                script.DoString(File.ReadAllText(path), null, file);
            }
            catch (InterpreterException exception)
            {
                Log.Error("{Tag} {Level}: loading {Script} failed: {Message}", Tag, _level, file, exception.DecoratedMessage ?? exception.Message);
                script = null;
            }
        }
        _scripts[file] = script;
        return script;
    }

    private void WarnOnce(string key, string template, params object?[] values)
    {
        lock (_lock)
            if (!_warned.Add(key))
                return;
        Log.Warning(template, [Tag, _level, .. values]);
    }

    // ZScript's side of the calls

    internal int StateOf(string objective) =>
        _byName.TryGetValue(objective, out ObjectiveRun? run) ? run.State : Unknown(objective, -1);

    internal int TargetStateOf(string objective)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
            return Unknown(objective, -1);
        // [guess] the state a timed step leads to, else the state itself
        return run.State == _states.Activating ? _states.Activated
            : run.State == _states.Deactivating ? _states.Deactivated
            : _states.States.TryGetValue("Repairing", out int repairing) && run.State == repairing ? _states.IdOf("Repaired")
            : _states.States.TryGetValue("Retaking", out int retaking) && run.State == retaking ? _states.IdOf("Retaken")
            : run.State;
    }

    internal void SetState(string objective, string caller, int state)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
        {
            Unknown(objective, 0);
            return;
        }
        if (state < 0 || state > byte.MaxValue)
        {
            Log.Warning("{Tag} {Level}: {Caller} set {Objective} to state {State}, which isn't one", Tag, _level, caller, run.Info, state);
            return;
        }
        _host.SetObjectiveState(run, (byte)state, $"script ({caller})");
    }

    /// <summary>
    /// Mission_EnableObjective / Mission_DisableObjective, as the game's own
    /// example scripts describe them (objective_control/chaining_example.lua,
    /// deactivate_ability_example.lua): disabling "puts the objective in the
    /// Inactive state", enabling "puts the objective in the Deactivated state
    /// if it is currently disabled" [C: the scripts' comments].
    /// </summary>
    internal void SetEnabled(string objective, string caller, bool enabled)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
        {
            Unknown(objective, 0);
            return;
        }
        if (enabled && run.State != _states.Inactive)
            return;
        _host.SetObjectiveState(run, enabled ? _states.Deactivated : _states.Inactive, $"script ({caller})");
    }

    /// <summary>Mission_LockObjective: state Locked, unless it already is (2.12 binding 0x6831d0) [C].</summary>
    internal void Lock(string objective)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
        {
            Unknown(objective, 0);
            return;
        }
        int locked = _states.IdOf("Locked");
        if (run.State != locked)
            _host.SetObjectiveState(run, (byte)locked, "script (Mission_LockObjective)");
    }

    /// <summary>
    /// CommandAbility_Enable_* and _Disable_*: which leader abilities a
    /// platoon has, by objective (2.12 binding 0x6e2a18 calls the platoon's
    /// slot 0x54). Read by the leaders' ability checks (<c>ScriptAllows</c>),
    /// with the platoon's name from mag-squad-spawns.json.
    /// </summary>
    internal void SetAbility(string ability, string platoon, bool enabled)
    {
        lock (_abilities)
            _abilities[(platoon, ability)] = enabled;
        Log.Information("{Tag} {Level}: {Platoon} may {Verb} use {Ability}", Tag, _level, platoon, enabled ? "now" : "no longer", ability);
    }

    /// <summary>Whether a platoon's ability was last enabled; null if no script has said.</summary>
    public bool? AbilityEnabled(string platoon, string ability)
    {
        lock (_abilities)
            return _abilities.TryGetValue((platoon, ability), out bool enabled) ? enabled : null;
    }

    private readonly Dictionary<(string Platoon, string Ability), bool> _abilities = [];

    /// <summary>
    /// DamageVolume(volume, four amounts, type, source): Acquisition switches
    /// its transports' 9 × 3 × 9 m Crushed volumes on with -1s and off with 0s.
    /// Recorded, not applied: who it hurts isn't read (the binding, 0x6840e0, is
    /// long), and a wrong guess would kill players hacking a transport.
    /// </summary>
    internal void SetDamageVolume(string volume, bool lethal)
    {
        lock (_volumes)
            _volumes[volume] = lethal;
        Log.Information("{Tag} {Level}: damage volume {Volume} is {State} (not applied yet)", Tag, _level, volume, lethal ? "on" : "off");
    }

    /// <summary>The damage volumes scripts have switched on.</summary>
    public IReadOnlyList<string> DamageVolumesOn
    {
        get
        {
            lock (_volumes)
                return [.. _volumes.Where(v => v.Value).Select(v => v.Key)];
        }
    }

    private readonly Dictionary<string, bool> _volumes = [];

    /// <summary>
    /// Game_SetScoreBleed(seconds, amount, team): the Lua binding (1.00
    /// 0x7bfaa8) passes seconds × 1000 as the interval in ms, the amount and
    /// the team to SimGameState (0x7eb310) [C]; see <see cref="GameScore"/>.
    /// </summary>
    internal void SetScoreBleed(double seconds, double amount, double team)
    {
        uint interval = (uint)Math.Max(0, seconds * 1000);
        Log.Information("{Tag} {Level}: team {Team} bleeds {Amount} point(s) every {Interval} ms", Tag, _level, (int)team, (int)amount, interval);
        _host.SetScoreBleed((int)team, interval, (int)amount);
    }

    /// <summary>Mission_GetObjectiveOwnerTeam: the owner, -1 for none (2.12 0x6828dc reads the u16; ours keeps 0xff for none, as the setter stores it).</summary>
    internal int OwnerTeamOf(string objective) =>
        _byName.TryGetValue(objective, out ObjectiveRun? run) ? TeamNumber(run.Team) : Unknown(objective, -1);

    /// <summary>Mission_GetObjectiveControlTeam: the team with control, -1 for none (2.12 0x682828).</summary>
    internal int ControlTeamOf(string objective) =>
        _byName.TryGetValue(objective, out ObjectiveRun? run) ? TeamNumber(run.ControlTeam) : Unknown(objective, -1);

    private static int TeamNumber(byte team) => team == ObjectiveRun.NoTeam ? -1 : team;

    /// <summary>
    /// Mission_SetObjectiveOwnerTeam and _ControlTeam (2.12 0x683e90, 0x683d64):
    /// a team past the game's count is ignored, a negative one means none [C].
    /// </summary>
    internal void SetTeam(string objective, double team, bool control)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
        {
            Unknown(objective, 0);
            return;
        }
        int number = (int)team;
        if (number >= _host.TeamCount)
            return;
        byte value = number < 0 ? ObjectiveRun.NoTeam : (byte)number;
        lock (run)
        {
            if (control)
                run.ControlTeam = value;
            else
                run.Team = value;
        }
        _host.ObjectiveChanged(run);
    }

    /// <summary>PlayObjectiveSequence(objective, index): sets the sequence field (2.12 0x683fe0 → slot 0xd8, 0x6a408c) [C]. Arrays of objects that aren't objectives have no field here; they're logged.</summary>
    internal void PlaySequence(string objective, int index)
    {
        if (!_byName.TryGetValue(objective, out ObjectiveRun? run))
        {
            WarnOnce($"sequence:{objective}", "{Tag} {Level}: a script played a sequence of {Object}, which isn't one of the level's objectives", objective);
            return;
        }
        lock (run)
            run.PlaySequence(index, _host.Now);
        _host.ObjectiveChanged(run);
    }

    internal void ChangeTeamScore(double team, double amount)
    {
        Log.Information("{Tag} {Level}: team {Team}'s score moves by {Amount}", Tag, _level, (int)team, (int)amount);
        _host.ChangeTeamScore((int)team, (int)amount);
    }

    internal void SetGlobalFlag(int flag, bool value)
    {
        Log.Information("{Tag} {Level}: global flag {Flag} ({Name}) = {Value}", Tag, _level, flag, GlobalFlagTypes.NameOf(flag), value);
        _host.SetGlobalFlag(flag, value);
    }

    internal void Print(string text) => Log.Information("{Tag} {Level}: {Text}", Tag, _level, text);

    internal void NotImplemented(string name, string arguments) =>
        Log.Information("{Tag} {Level}: ZScript.{Name}({Arguments}) isn't implemented yet; ignored", Tag, _level, name, arguments);

    private int Unknown(string objective, int result)
    {
        WarnOnce($"objective:{objective}", "{Tag} {Level}: a script named {Object}, which isn't one of the level's objectives", objective);
        return result;
    }

    internal ObjectiveStates States => _states;
}

/// <summary>What the scripts change outside themselves: an objective's state (replicated and hooked like any other change), the score bleed and the global flags.</summary>
public interface IObjectiveScriptHost
{
    /// <summary>The game's teams.</summary>
    int TeamCount { get; }

    /// <summary>The time on the game server's clock (ms).</summary>
    uint Now { get; }

    void SetObjectiveState(ObjectiveRun run, byte state, string by);

    /// <summary><paramref name="team"/> loses <paramref name="amount"/> every <paramref name="interval"/> ms (0 for either stops it).</summary>
    void SetScoreBleed(int team, uint interval, int amount);

    void SetGlobalFlag(int flag, bool value);

    /// <summary>Game_ChangeTeamScore: moves a team's points (negative takes them away).</summary>
    void ChangeTeamScore(int team, int amount);

    /// <summary>Something replicated about an objective changed without a change of state: its owner, control team or sequence.</summary>
    void ObjectiveChanged(ObjectiveRun run);
}

/// <summary>
/// The global flags scripts set (GlobalFlag.kGF_*): the ELFs name only
/// kGF_PulseClock and kGF_Max (both builds), so PulseClock is flag 0 and
/// there is no other [C: names; the value is their order]. A flag is a bit of
/// the game state's u8 (<see cref="Protocol.GameStateObject.GlobalFlags"/>);
/// PulseClock makes the HUD's clock pulse while C is armed [guess: the name].
/// </summary>
public static class GlobalFlagTypes
{
    public static readonly IReadOnlyList<string> Names = ["kGF_PulseClock"];

    public static string NameOf(int flag) => flag >= 0 && flag < Names.Count ? Names[flag] : $"flag {flag}";
}

/// <summary>
/// The ZScript table a script sees: the game functions its server scripts
/// call (24 across the disc's scripts, objectivescripts.py) and the
/// constant tables. ObjectiveState comes from the build's state table,
/// GlobalFlag from <see cref="GlobalFlagTypes"/>; any other name falls back to a stand-in (see <see cref="ObjectiveScripting"/>).
/// </summary>
internal sealed class ZScriptFunctions
{
    public Table Table { get; }

    public ZScriptFunctions(Script script, ObjectiveScripting scripting)
    {
        Table = new Table(script);
        Table objectiveStates = new(script);
        foreach ((string name, int value) in scripting.States.States)
            objectiveStates[$"kObjectiveState{name}"] = value;
        Table["ObjectiveState"] = objectiveStates;
        Table globalFlags = new(script);
        for (int flag = 0; flag < GlobalFlagTypes.Names.Count; flag++)
            globalFlags[GlobalFlagTypes.Names[flag]] = flag;
        Table["GlobalFlag"] = globalFlags;

        Set("DebugPrint", args => { scripting.Print(args.Count > 0 ? args[0].ToPrintString() : ""); return DynValue.Nil; });
        Set("Mission_GetObjectiveState", args => DynValue.NewNumber(scripting.StateOf(Name(args, 0))));
        Set("Mission_GetObjectiveTargetState", args => DynValue.NewNumber(scripting.TargetStateOf(Name(args, 0))));
        Set("Mission_IsObjectiveCompleted", args => DynValue.NewBoolean(scripting.StateOf(Name(args, 0)) == scripting.States.Completed));
        Set("Mission_SetObjectiveState", args =>
        {
            scripting.SetState(Name(args, 0), args.Count > 1 ? args[1].ToPrintString() : "?", (int)args[2].Number);
            return DynValue.Nil;
        });
        Set("Mission_GetObjectiveOwnerTeam", args => DynValue.NewNumber(scripting.OwnerTeamOf(Name(args, 0))));
        Set("Mission_GetObjectiveControlTeam", args => DynValue.NewNumber(scripting.ControlTeamOf(Name(args, 0))));
        Set("Mission_SetObjectiveOwnerTeam", args =>
        {
            scripting.SetTeam(Name(args, 0), args[1].Number, control: false);
            return DynValue.Nil;
        });
        Set("Mission_SetObjectiveControlTeam", args =>
        {
            scripting.SetTeam(Name(args, 0), args[1].Number, control: true);
            return DynValue.Nil;
        });
        Set("Mission_SetObjectiveCompleted", args =>
        {
            scripting.SetState(Name(args, 0), "Mission_SetObjectiveCompleted", scripting.States.Completed);
            return DynValue.Nil;
        });
        Set("PlayObjectiveSequence", args =>
        {
            scripting.PlaySequence(Name(args, 0), (int)args[1].Number);
            return DynValue.Nil;
        });
        Set("Game_ChangeTeamScore", args =>
        {
            scripting.ChangeTeamScore(args[0].Number, args[1].Number);
            return DynValue.Nil;
        });
        Set("Mission_EnableObjective", args =>
        {
            scripting.SetEnabled(Name(args, 0), "Mission_EnableObjective", enabled: true);
            return DynValue.Nil;
        });
        Set("Mission_DisableObjective", args =>
        {
            scripting.SetEnabled(Name(args, 0), "Mission_DisableObjective", enabled: false);
            return DynValue.Nil;
        });
        Set("Mission_LockObjective", args =>
        {
            scripting.Lock(Name(args, 0));
            return DynValue.Nil;
        });
        Set("DamageVolume", args =>
        {
            scripting.SetDamageVolume(Name(args, 0), args.Count > 1 && args[1].Type == DataType.Number && args[1].Number != 0);
            return DynValue.Nil;
        });
        // Training's tips are the client's own HUD: nothing for a server to do.
        Set("Training_ShowTip", _ => DynValue.Nil);
        Set("Game_SetScoreBleed", args =>
        {
            scripting.SetScoreBleed(args[0].Number, args[1].Number, args[2].Number);
            return DynValue.Nil;
        });
        Set("Game_SetGlobalFlag", args =>
        {
            if (args[0].Type == DataType.Number)
                scripting.SetGlobalFlag((int)args[0].Number, args[1].CastToBool());
            else
                scripting.NotImplemented("Game_SetGlobalFlag", $"{args[0].ToPrintString()}, {args[1].ToPrintString()}");
            return DynValue.Nil;
        });

        foreach (string ability in CommandAbilities)
        {
            Set($"CommandAbility_Enable_{ability}", args =>
            {
                scripting.SetAbility(ability, Name(args, 0), enabled: true);
                return DynValue.Nil;
            });
            Set($"CommandAbility_Disable_{ability}", args =>
            {
                scripting.SetAbility(ability, Name(args, 0), enabled: false);
                return DynValue.Nil;
            });
        }

        Table meta = new(script);
        meta["__index"] = DynValue.NewCallback((_, args) => DynValue.NewTable(StandIn(script, scripting, args[1].ToPrintString())));
        Table.MetaTable = meta;
    }

    /// <summary>The leader abilities scripts switch (the names in their CommandAbility_* calls).</summary>
    private static readonly string[] CommandAbilities = ["ClusterBomb", "GasBombardment", "GuidedArtillery", "MortarBarrage", "PrecisionStrike", "ReconUAV", "Sensor", "StrafingRun"];

    private void Set(string name, Func<CallbackArguments, DynValue> body) =>
        Table[name] = DynValue.NewCallback((_, args) => body(args), name);

    private static string Name(CallbackArguments args, int index) => args[index].ToPrintString();

    /// <summary>A name ZScript doesn't implement: called, it logs and returns nil; indexed, it gives "Name.Key" (a constant).</summary>
    private static Table StandIn(Script script, ObjectiveScripting scripting, string name)
    {
        Table standIn = new(script);
        Table meta = new(script);
        meta["__index"] = DynValue.NewCallback((_, args) => DynValue.NewString($"{name}.{args[1].ToPrintString()}"));
        meta["__call"] = DynValue.NewCallback((_, args) =>
        {
            scripting.NotImplemented(name, string.Join(", ", Enumerable.Range(1, Math.Max(0, args.Count - 1)).Select(i => args[i].ToPrintString())));
            return DynValue.Nil;
        });
        standIn.MetaTable = meta;
        return standIn;
    }
}
