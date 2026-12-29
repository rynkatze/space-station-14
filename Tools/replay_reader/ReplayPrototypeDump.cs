#nullable enable
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Content.IntegrationTests.Fixtures;
using Content.Shared.Contraband;
using Content.Shared.FixedPoint;
using Content.Shared.GameTicking.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.NPC.Components;
using Content.Shared.Objectives.Components;
using Content.Shared.Roles.Components;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Replays;

/// <summary>Dumps the prototype details that only the server knows, for the replay reader.</summary>
[Explicit]
public sealed class ReplayPrototypeDump : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = false };

    private sealed record ProtoInfo(
        bool Gun, bool Syndicate, bool StealTarget, string[] Factions, bool GameRule, bool Objective, bool Mob,
        bool AntagRole, string? Antag, bool CrewRole, double Crit, double Dead, string[] Comps);

    private readonly Dictionary<string, ProtoInfo> _protos = new();
    private readonly Dictionary<(Type, string), MemberInfo?> _members = new();
    private IPrototypeManager _proto = default!;
    private IComponentFactory _factory = default!;

    private void Write(object o) => TestContext.Out.WriteLine(JsonSerializer.Serialize(o));

    [Test]
    public async Task Dump()
    {
        _proto = Server.ProtoMan;
        _factory = Server.EntMan.ComponentFactory;
        await Server.WaitPost(() =>
        {
            foreach (var p in _proto.EnumeratePrototypes<EntityPrototype>().ToList())
                Info(p.ID);
        });
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("REPLAY_OUT")!, JsonSerializer.Serialize(_protos));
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

    private ProtoInfo Info(string id)
    {
        if (_protos.TryGetValue(id, out var info))
            return info;
        if (!_proto.TryIndex<EntityPrototype>(id, out var p))
            return _protos[id] = new(false, false, false, Array.Empty<string>(), false, false, false, false, null, false, 0, 0, Array.Empty<string>());
        p.TryComp<ContrabandComponent>(out var contraband, _factory);
        p.TryComp<MindRoleComponent>(out var role, _factory);
        p.TryComp<MobThresholdsComponent>(out var thresholds, _factory);
        double crit = 0, dead = 0;
        if (thresholds != null && Get(thresholds, "Thresholds") is IDictionary d)
        {
            foreach (DictionaryEntry kv in d)
            {
                if (kv.Value is MobState.Critical) crit = ((FixedPoint2) kv.Key).Double();
                if (kv.Value is MobState.Dead) dead = ((FixedPoint2) kv.Key).Double();
            }
        }

        string[] factions = Array.Empty<string>();
        if (p.TryComp<NpcFactionMemberComponent>(out var fac, _factory) && Get(fac, "Factions") is IEnumerable fs)
            factions = fs.Cast<object>().Select(f => f.ToString()!).ToArray();
        return _protos[id] = new(
            p.TryComp<GunComponent>(out _, _factory),
            Get(contraband, "Severity")?.ToString() == "Syndicate",
            p.TryComp<StealTargetComponent>(out _, _factory),
            factions,
            p.TryComp<GameRuleComponent>(out _, _factory),
            p.TryComp<ObjectiveComponent>(out _, _factory),
            p.TryComp<MobStateComponent>(out _, _factory),
            role?.Antag ?? false,
            role?.AntagPrototype?.ToString(),
            id == "MindRoleJob",
            crit, dead, p.Components.Keys.Select(k => k.ToString()!).ToArray());
    }

}
