#nullable enable
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Shared.FixedPoint;
using Content.Shared.Chat;
using Robust.Client;
using Robust.Client.Replays.Loading;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Replays;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Client.Replay;

/// <summary>
/// Reads a server replay without playing it, and writes out what a round recorder would have seen.
/// Set REPLAY_PATH, REPLAY_PROTOS and REPLAY_OUT. Must be built from the commit that recorded the replay.
/// </summary>
public sealed class ReplayAnalysis
{
    private sealed class Ent
    {
        public string? Proto;
        public string? Name;
        public Dictionary<string, object?> Comps = new();
    }

    private sealed record ProtoInfo(
        bool Gun, bool Syndicate, bool StealTarget, string[] Factions, bool GameRule, bool Objective, bool Mob,
        bool AntagRole, string? Antag, bool CrewRole, double Crit, double Dead, string[] Comps);

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IncludeFields = true,
    };

    private readonly Dictionary<NetEntity, Ent> _ents = new();
    private Dictionary<string, ProtoInfo> _protos = new();
    private readonly Dictionary<string, (Dictionary<string, object?> States, HashSet<string> Names)> _implicit = new();
    private readonly Dictionary<(Type, string), MemberInfo?> _members = new();
    private readonly Dictionary<ushort, string> _netNames = new();
    private ITaskManager _task = default!;
    private StreamWriter _out = default!;
    private double _now;

    /// <summary>Call from the main thread. Exits the process when done.</summary>
    public static void Start()
    {
        var deps = IoCManager.Instance!;
        var reader = new ReplayAnalysis { _task = deps.Resolve<ITaskManager>() };
        Task.Run(async () =>
        {
            try
            {
                await reader.Analyse(deps);
            }
            catch (Exception e)
            {
                Console.WriteLine($"REPLAY FAILED {e}");
                Environment.Exit(1);
            }

            Environment.Exit(0);
        });
    }

    private Task OnMain(Action action)
    {
        var tcs = new TaskCompletionSource();
        _task.RunOnMainThread(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception e)
            {
                tcs.SetException(e);
            }
        });
        return tcs.Task;
    }

    private async Task Analyse(IDependencyCollection deps)
    {
        var path = Environment.GetEnvironmentVariable("REPLAY_PATH")!;
        var limit = int.Parse(Environment.GetEnvironmentVariable("REPLAY_LIMIT") ?? "1000000");
        _out = new StreamWriter(Environment.GetEnvironmentVariable("REPLAY_OUT")!) { AutoFlush = true };
        _protos = JsonSerializer.Deserialize<Dictionary<string, ProtoInfo>>(await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("REPLAY_PROTOS")!))!;

        var ser = deps.Resolve<IRobustSerializer>();
        var cFactory = deps.Resolve<IComponentFactory>();
        using var zip = ZipFile.OpenRead(path);
        var meta = await new StreamReader(zip.GetEntry("_replay/replay.yml")!.Open()).ReadToEndAsync();
        string Meta(string key) => meta.Split('\n').First(l => l.StartsWith(key + ":")).Split(": ")[1].Trim();
        Write(new
        {
            type = "check",
            typeHashOk = Meta("typeHash") == ser.GetSerializableTypesHashString(),
            componentHashOk = Meta("componentHash") == Convert.ToHexString(cFactory.GetHash(true)),
            roundId = Meta("roundId"),
        });

        foreach (var reg in cFactory.NetworkedComponents!)
            _netNames[reg.NetID!.Value] = reg.Name;

        var loader = deps.Resolve<IReplayLoadManager>();
        var getImplicit = loader.GetType().GetMethod("GetImplicitData", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await OnMain(() =>
        {
            var c = deps.Resolve<IBaseClient>();
            if (c.RunLevel == ClientRunLevel.Initialize)
                c.StartSinglePlayer();
            using var strings = zip.GetEntry("_replay/strings.dat")!.Open();
            var ms = new MemoryStream();
            strings.CopyTo(ms);
            var set = ser.GetType().GetMethod("SetStringSerializerPackage")!;
            set.Invoke(ser, new object[] { Convert.FromHexString(Meta("stringHash")), ms.ToArray() });
        });

        async Task EnsureImplicit(IEnumerable<string> protos)
        {
            var need = protos.Where(p => !_implicit.ContainsKey(p)).Distinct().ToList();
            if (need.Count == 0)
                return;
            await OnMain(() =>
            {
                foreach (var p in need)
                {
                    var dict = new Dictionary<string, object?>();
                    var names = new HashSet<string>();
                    try
                    {
                        var (list, set) = ((List<ComponentChange>, HashSet<ushort>)) getImplicit.Invoke(loader, new object[] { p })!;
                        foreach (var ch in list)
                            dict[_netNames[ch.NetID]] = ch.State;
                    }
                    catch (Exception e)
                    {
                        Write(new { type = "error", proto = p, error = e.InnerException?.Message ?? e.Message });
                    }

                    _implicit[p] = (dict, names);
                }
            });
        }

        // Decode a few files ahead on other threads. Order is kept by the queue.
        var queue = new BlockingCollection<Task<List<(GameState, ReplayMessage)>>>(6);
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < limit; i++)
            {
                var entry = zip.GetEntry($"_replay/data_{i}.dat");
                if (entry == null)
                    break;
                var ms = new MemoryStream();
                using (var s = entry.Open())
                    s.CopyTo(ms);
                queue.Add(Task.Run(() =>
                {
                    var len = BitConverter.ToInt32(ms.GetBuffer(), 0);
                    ms.Position = 4;
                    var raw = new MemoryStream(len);
                    using (var z = new ZStdDecompressStream(ms, false))
                        z.CopyTo(raw);
                    raw.Position = 0;
                    var res = new List<(GameState, ReplayMessage)>();
                    while (raw.Position < raw.Length)
                    {
                        ser.DeserializeDirect(raw, out GameState st);
                        ser.DeserializeDirect(raw, out ReplayMessage msg);
                        res.Add((st, msg));
                    }

                    return res;
                }));
            }

            queue.CompleteAdding();
        });

        uint first = 0;
        var next = 0.0;
        var sw = Stopwatch.StartNew();
        foreach (var task in queue.GetConsumingEnumerable())
        {
            var block = await task;
            await EnsureImplicit(block.SelectMany(b => b.Item1.EntityStates.Value ?? Array.Empty<EntityState>())
                .Where(e => !_ents.ContainsKey(e.NetEntity)).Select(PrototypeOf).Where(p => p != null)!);
            foreach (var (state, msg) in block)
            {
                if (first == 0)
                    first = state.ToSequence.Value;
                _now = Math.Round((state.ToSequence.Value - first) / 30.0, 1);
                foreach (var p in state.PlayerStates.Value ?? Array.Empty<SessionState>())
                    _players[p.UserId.ToString()] = p;
                Apply(state);
                foreach (var m in msg.Messages)
                {
                    if (m is ChatMessage chat)
                        Write(new { type = "chat", t = _now, ch = chat.Channel.ToString(), from = chat.SenderEntity.Id, msg = chat.Message, wrap = chat.SenderEntity.Id == 0 ? chat.WrappedMessage : null });
                }

                if (_now < next)
                    continue;
                next += 30;
                Sample();
            }
        }

        Sample();
        await reader;
        Write(new { type = "done", seconds = sw.Elapsed.TotalSeconds, ents = _ents.Count });
        await _out.DisposeAsync();
    }

    private readonly Dictionary<string, SessionState> _players = new();
    private readonly Dictionary<string, double> _damage = new();
    private readonly Dictionary<string, int> _destroyed = new();
    private int _spawnedCasings;

    private void Write(object o) => _out.WriteLine(JsonSerializer.Serialize(o, Json));

    private string? PrototypeOf(EntityState state)
    {
        foreach (var ch in state.ComponentChanges.Value)
        {
            if (_netNames[ch.NetID] == "MetaData")
                return (string?) Get(ch.State, "PrototypeId");
        }

        return null;
    }

    private void Apply(GameState state)
    {
        foreach (var es in state.EntityStates.Value ?? Array.Empty<EntityState>())
        {
            var isNew = !_ents.TryGetValue(es.NetEntity, out var ent);
            if (isNew)
            {
                ent = new Ent { Proto = PrototypeOf(es) };
                if (ent.Proto != null)
                    ent.Comps = new(_implicit[ent.Proto].States);
                _ents[es.NetEntity] = ent;
            }

            if (es.NetComponents != null)
            {
                var keep = es.NetComponents.Select(n => _netNames[n]).ToHashSet();
                foreach (var key in ent!.Comps.Keys.Where(k => !keep.Contains(k)).ToList())
                    ent.Comps.Remove(key);
            }

            foreach (var ch in es.ComponentChanges.Value ?? Array.Empty<ComponentChange>())
            {
                var name = _netNames[ch.NetID];
                object? old = null;
                ent!.Comps.TryGetValue(name, out old);
                object? val = ch.State;
                if (ch.State is IComponentDeltaState delta)
                    val = old is IComponentState full ? delta.CreateNewFullState(full) : old;
                ent.Comps[name] = val;
                if (name == "MetaData")
                    ent.Name = (string?) Get(val, "Name") ?? ent.Name;
                else if (!isNew)
                    Changed(es.NetEntity, ent, name, old, val);
            }

            if (isNew)
                Spawned(es.NetEntity, ent!);
        }

        foreach (var del in state.EntityDeletions.Value ?? Array.Empty<NetEntity>())
        {
            if (!_ents.Remove(del, out var ent) || ent.Proto == null)
                continue;
            var info = Info(ent.Proto);
            if (info.GameRule || info.Comps.Contains("GhostRole"))
                Write(new { type = "deleted", t = _now, id = del.Id, proto = ent.Proto });
            if (ent.Comps.ContainsKey("MobState") && Get(ent.Comps.GetValueOrDefault("MindContainer"), "LastMind") is NetEntity lm && lm.Valid)
                Write(new { type = "bodygone", t = _now, id = del.Id, proto = ent.Proto, state = Get(ent.Comps["MobState"], "CurrentState")?.ToString(), mind = lm.Id });
            if (ent.Proto.StartsWith("Wall") || ent.Proto.Contains("Window") || ent.Proto.StartsWith("Airlock"))
                _destroyed[ent.Proto] = _destroyed.GetValueOrDefault(ent.Proto) + 1;
        }
    }

    private void Spawned(NetEntity id, Ent ent)
    {
        if (ent.Proto == null)
            return;
        var info = Info(ent.Proto);
        if (info.GameRule)
            Write(new { type = "rule", t = _now, id = id.Id, proto = ent.Proto });
        if (info.Comps.Contains("GhostRole") || info.Comps.Contains("GhostRoleMobSpawner"))
            Write(new { type = "ghostrole", t = _now, id = id.Id, proto = ent.Proto });
        if (info.AntagRole)
            Write(new { type = "antagrole", t = _now, id = id.Id, proto = ent.Proto, mind = Parent(ent).Id });
        if (ent.Proto.StartsWith("Explosion") || ent.Comps.ContainsKey("ExplosionVisuals"))
            Write(new { type = "explosion", t = _now, station = StationOf(id)?.Id, place = Place(id) });
        if (ent.Proto.StartsWith("Anomaly") && ent.Comps.ContainsKey("Anomaly"))
            Write(new { type = "anomaly", t = _now, proto = ent.Proto });
        if (ent.Proto.StartsWith("Cartridge") || ent.Proto.StartsWith("Bullet") || ent.Comps.ContainsKey("Projectile"))
            _spawnedCasings++;
    }

    private void Changed(NetEntity id, Ent ent, string name, object? old, object? val)
    {
        if (name == "MobState")
        {
            var a = Get(old, "CurrentState")?.ToString();
            var b = Get(val, "CurrentState")?.ToString();
            if (a != b && Get(ent.Comps.GetValueOrDefault("MindContainer"), "LastMind") is NetEntity mind && mind.Valid)
                Write(new { type = "mob", t = _now, id = id.Id, proto = ent.Proto, from = a, to = b, mind = mind.Id, station = StationOf(id)?.Id });
        }
        else if (name == "Damageable" && Get(ent.Comps.GetValueOrDefault("MindContainer"), "LastMind") is NetEntity mind && mind.Valid)
        {
            var diff = Damage(val) - Damage(old);
            if (diff > 0)
                _damage[id.Id + ""] = _damage.GetValueOrDefault(id.Id + "") + diff;
        }
        else if (name is "AlertLevel" && Get(old, "CurrentAlertLevel")?.ToString() != Get(val, "CurrentAlertLevel")?.ToString())
            Write(new { type = "alert", t = _now, level = Get(val, "CurrentAlertLevel")?.ToString(), station = id.Id });
        else if (name is "TradeStation")
            Write(new { type = "trade", t = _now, hacked = Get(val, "Hacked") });
        else if (name == "Anomaly" && (Get(val, "Severity") is float s && s >= 1 && Get(old, "Severity") is float s0 && s0 < 1))
            Write(new { type = "supercritical", t = _now, proto = ent.Proto });
    }

    private object? Get(object? state, string name)
    {
        if (state == null)
            return null;
        var type = state.GetType();
        if (!_members.TryGetValue((type, name), out var member))
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            member = (MemberInfo?) type.GetField(name, flags) ?? type.GetProperty(name, flags);
            _members[(type, name)] = member;
            if (member == null)
                Write(new { type = "error", missing = $"{type.Name}.{name}", has = string.Join(",", type.GetMembers(flags).OfType<FieldInfo>().Select(f => f.Name)) });
        }

        return member switch { FieldInfo f => f.GetValue(state), PropertyInfo p => p.GetValue(state), _ => null };
    }

    private static readonly ProtoInfo Unknown = new(false, false, false, Array.Empty<string>(), false, false, false, false, null, false, 0, 0, Array.Empty<string>());

    private ProtoInfo Info(string id) => _protos.GetValueOrDefault(id) ?? Unknown;

    private double Damage(object? state)
    {
        var total = 0.0;
        if (Get(Get(state, "Damage"), "DamageDict") is IDictionary d)
        {
            foreach (var v in d.Values)
                total += ((FixedPoint2) v!).Double();
        }

        return total;
    }

    private NetEntity Parent(Ent ent) => Get(ent.Comps.GetValueOrDefault("Transform"), "ParentID") is NetEntity p ? p : NetEntity.Invalid;

    private NetEntity? StationOf(NetEntity id)
    {
        for (var i = 0; i < 40 && _ents.TryGetValue(id, out var e); i++)
        {
            if (e.Comps.TryGetValue("StationMember", out var m))
                return (NetEntity?) Get(m, "Station");
            if (e.Comps.ContainsKey("MapGrid"))
                return null;
            id = Parent(e);
        }

        return null;
    }

    private NetEntity? Holder(NetEntity id)
    {
        for (var i = 0; i < 40 && _ents.TryGetValue(id, out var e); i++)
        {
            if (e.Comps.ContainsKey("MobState"))
                return id;
            id = Parent(e);
        }

        return null;
    }

    /// <summary>Name of the grid or map that something is on.</summary>
    private string? Place(NetEntity id)
    {
        string? last = null;
        for (var i = 0; i < 40 && _ents.TryGetValue(id, out var e); i++)
        {
            last = e.Name;
            if (e.Comps.ContainsKey("MapGrid"))
                return e.Name;
            id = Parent(e);
        }

        return last;
    }

    private void Sample()
    {
        var children = new Dictionary<NetEntity, List<NetEntity>>();
        foreach (var (id, e) in _ents)
        {
            var parent = Parent(e);
            if (!children.TryGetValue(parent, out var list))
                children[parent] = list = new();
            list.Add(id);
        }

        IEnumerable<NetEntity> Carried(NetEntity id)
        {
            var stack = new Stack<NetEntity>();
            stack.Push(id);
            while (stack.TryPop(out var p))
            {
                foreach (var c in children.GetValueOrDefault(p) ?? new())
                {
                    stack.Push(c);
                    yield return c;
                }
            }
        }

        var minds = new List<object>();
        foreach (var (id, e) in _ents)
        {
            if (!e.Comps.TryGetValue("Mind", out var mind))
                continue;
            var roles = (children.GetValueOrDefault(id) ?? new()).Select(c => _ents[c]).Where(r => r.Proto?.StartsWith("MindRole") == true).ToList();
            var owned = Get(mind, "OwnedEntity") as NetEntity?;
            var orig = Get(mind, "OriginalOwnedEntity") as NetEntity?;
            var body = owned is { } o ? _ents.GetValueOrDefault(o) : null;
            var guns = 0;
            var synd = new List<string>();
            var tc = 0.0;
            var steal = new List<string>();
            if (body != null)
            {
                foreach (var c in Carried(owned!.Value))
                {
                    var ce = _ents[c];
                    if (ce.Proto == null)
                        continue;
                    var info = Info(ce.Proto);
                    if (info.Gun) guns++;
                    if (ce.Proto.StartsWith("Telecrystal"))
                        tc += Convert.ToDouble(Get(ce.Comps.GetValueOrDefault("Stack"), "Count") ?? 1);
                    else if (info.Syndicate) synd.Add(ce.Proto);
                    if (info.StealTarget) steal.Add(ce.Proto);
                }
            }

            object? Comp(string n) => body?.Comps.GetValueOrDefault(n);
            var bi = body?.Proto is { } bp ? Info(bp) : null;
            minds.Add(new
            {
                mind = id.Id,
                body = owned?.Id,
                origBody = orig?.Id,
                origExists = orig is { } oo && _ents.ContainsKey(oo),
                origState = orig is { } o2 && _ents.TryGetValue(o2, out var oe) ? Get(oe.Comps.GetValueOrDefault("MobState"), "CurrentState")?.ToString() : null,
                visiting = Get(mind, "VisitingEntity") != null,
                proto = body?.Proto,
                user = Get(mind, "UserId")?.ToString(),
                origUser = Get(mind, "OriginalOwnerUserId")?.ToString(),
                name = Get(mind, "CharacterName") as string,
                roles = roles.Select(r => r.Proto).ToArray(),
                crew = roles.Any(r => Info(r.Proto!).CrewRole),
                antag = roles.Where(r => Info(r.Proto!).AntagRole).Select(r => r.Proto).ToArray(),
                state = Get(Comp("MobState"), "CurrentState")?.ToString(),
                dmg = Math.Round(Damage(Comp("Damageable")), 1),
                crit = bi?.Crit,
                rotting = body?.Comps.ContainsKey("Rotting"),
                zombie = body?.Comps.ContainsKey("Zombie"),
                ghost = body?.Comps.ContainsKey("Ghost"),
                unrevivable = body?.Comps.ContainsKey("Unrevivable"),
                cuffs = Convert.ToInt32(Get(Comp("Cuffable"), "NumHandsCuffed") ?? 0),
                station = owned is { } o3 ? StationOf(o3)?.Id : null,
                place = owned is { } o4 ? Place(o4) : null,
                guns, synd, tc, steal,
            });
        }

        var stations = _ents.Where(e => e.Value.Comps.ContainsKey("StationData")).Select(e => new
        {
            id = e.Key.Id, name = e.Value.Name, proto = e.Value.Proto,
            alert = Get(e.Value.Comps.GetValueOrDefault("AlertLevel"), "CurrentAlertLevel")?.ToString(),
            funds = Get(e.Value.Comps.GetValueOrDefault("StationBankAccount"), "Accounts") is IDictionary d
                ? d.Keys.Cast<object>().ToDictionary(k => k.ToString()!, k => Convert.ToInt32(d[k])) : null,
        }).ToList();

        var air = new Dictionary<string, int>();
        var apc = new Dictionary<string, int>();
        var power = new Dictionary<string, int>();
        var hostiles = new Dictionary<string, int>();
        var tech = new List<object>();
        var nasties = new List<object>();
        var anomalies = 0;
        var fires = 0;
        foreach (var (id, e) in _ents)
        {
            if (e.Proto == null)
                continue;
            if (e.Comps.TryGetValue("ApcPowerReceiver", out var recv) && Get(recv, "NeedsPower") is true && Get(recv, "PowerDisabled") is false)
            {
                var key = $"{StationOf(id)?.Id}:{Get(recv, "Powered")}";
                power[key] = power.GetValueOrDefault(key) + 1;
            }

            if ((e.Proto.StartsWith("AirAlarm") || e.Proto.StartsWith("APC"))
                && Get(e.Comps.GetValueOrDefault("Appearance"), "Data") is IDictionary data)
            {
                foreach (DictionaryEntry kv in data)
                {
                    var kn = kv.Key.ToString();
                    if (kn is not ("AlarmType" or "ChargeState"))
                        continue;
                    var key = $"{StationOf(id)?.Id}:{kv.Value}";
                    var target = kn == "AlarmType" ? air : apc;
                    target[key] = target.GetValueOrDefault(key) + 1;
                }
            }

            if (e.Comps.ContainsKey("OnFire")) fires++;
            if (e.Comps.ContainsKey("Anomaly")) anomalies++;
            if (e.Comps.TryGetValue("TechnologyDatabase", out var db) && e.Comps.ContainsKey("ResearchServer"))
                tech.Add(new { id = id.Id, station = StationOf(id)?.Id, n = (Get(db, "UnlockedTechnologies") as ICollection)?.Count });
            if (e.Comps.TryGetValue("Singularity", out var sing))
                nasties.Add(new { kind = "singularity", level = Convert.ToInt32(Get(sing, "Level")), station = StationOf(id)?.Id });
            if (e.Proto.StartsWith("TeslaEnergyBall"))
                nasties.Add(new { kind = "tesla", level = 0, station = StationOf(id)?.Id });
            if (e.Comps.TryGetValue("MobState", out var ms) && Get(ms, "CurrentState")?.ToString() == "Alive"
                && Get(e.Comps.GetValueOrDefault("MindContainer"), "Mind") is not NetEntity
                && Info(e.Proto).Factions is { Length: > 0 } f)
            {
                var key = $"{StationOf(id)?.Id}:{string.Join("+", f)}:{e.Proto}";
                hostiles[key] = hostiles.GetValueOrDefault(key) + 1;
            }
        }

        Write(new
        {
            type = "sample", t = _now, stations, air, apc, power, hostiles, tech, nasties, anomalies, fires,
            sessions = _players.Values.GroupBy(p => p.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            ghosts = _players.Values.Count(p => p.Status.ToString() == "InGame" && p.ControlledEntity is { } ce && _ents.TryGetValue(ce, out var ge) && ge.Comps.ContainsKey("Ghost")),
            roles = _ents.Count(e => e.Value.Proto is { } p && Info(p).Comps.Contains("GhostRole") && Get(e.Value.Comps.GetValueOrDefault("MindContainer"), "Mind") is not NetEntity),
            stores = _ents.Where(e => e.Value.Comps.ContainsKey("Store")).Select(e => new
            {
                id = e.Key.Id, proto = e.Value.Proto, parent = _ents.GetValueOrDefault(Parent(e.Value))?.Proto, holder = Holder(e.Key)?.Id,
                bal = Get(e.Value.Comps["Store"], "Balance") is IDictionary bd ? bd.Keys.Cast<object>().ToDictionary(k => k.ToString()!, k => ((FixedPoint2) bd[k]!).Double()) : null,
            }).Where(x => x.bal is { Count: > 0 }).ToList(),
            loose = _ents.Where(e => e.Value.Comps.ContainsKey("Singularity") || e.Value.Proto?.StartsWith("TeslaEnergyBall") == true).Select(e => new
            {
                proto = e.Value.Proto, parent = _ents.GetValueOrDefault(Parent(e.Value))?.Name,
                pos = Get(e.Value.Comps.GetValueOrDefault("Transform"), "LocalPosition")?.ToString(),
            }).ToList(),
            grids = _ents.Where(e => e.Value.Comps.ContainsKey("StationMember")).Select(e => new
            {
                name = e.Value.Name, pos = Get(e.Value.Comps.GetValueOrDefault("Transform"), "LocalPosition")?.ToString(),
                rot = Get(e.Value.Comps.GetValueOrDefault("Transform"), "Rotation")?.ToString(),
            }).ToList(),
            alarms = _ents.Where(e => e.Value.Proto?.StartsWith("AirAlarm") == true).GroupBy(e =>
                $"{StationOf(e.Key) != null}:{Get(e.Value.Comps.GetValueOrDefault("ApcPowerReceiver"), "Powered")}").ToDictionary(g => g.Key, g => g.Count()),
            damage = _damage.ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 1)),
            destroyed = new Dictionary<string, int>(_destroyed),
            casings = _spawnedCasings,
            minds,
        });
    }
}
