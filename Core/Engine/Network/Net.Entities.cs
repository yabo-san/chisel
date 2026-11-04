using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Rockwall;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Engine.Network;

/// <summary>
/// Per-entity network category (Dark: src/object/netprops.h:21-51).
/// </summary>
public enum NetworkCategory : byte
{
    /// <summary>Exists independently on every machine: effects, decals, details, sounds.</summary>
    LocalOnly = 0,
    /// <summary>One machine owns it (the host unless handed off); the others hold proxies.</summary>
    Hosted = 1,
}

public static partial class Net
{
    // NetID layout:
    //   0x00000001-0x00FFFFFF  map entities: index in the compiled map + 1. Every machine loads
    //                           the same map in the same order, so the IDs agree (Dark: objnet.cpp:1144-1210).
    //   0x01000000-0x04FFFFFF  runtime spawns: (creator slot + 1) << 24 | creator's counter
    //                           (Dark: objnet.cpp:394-481, global IDs netman.cpp:4176-4255).
    //   0xFF0000ss             player characters ("avatars") of slot ss.
    public const uint MaxMapNetID = 0x00FFFFFF;
    public static uint AvatarNetID(byte slot) => 0xFF000000u | slot;
    public static bool IsAvatarId(uint id) => (id & 0xFF000000u) == 0xFF000000u;
    public static bool IsRuntimeId(uint id) => id > MaxMapNetID && !IsAvatarId(id);
    static byte CreatorOf(uint id) => (byte)((id >> 24) - 1);

    static readonly Dictionary<uint, WorldEntity> registry = new();
    static readonly Dictionary<uint, (byte owner, ushort serial)> owners = new();
    static readonly HashSet<uint> despawnedMapEntities = new();
    static readonly HashSet<WorldEntity> dirty = new();
    static readonly HashSet<uint> claimed = new();
    static readonly Dictionary<uint, Action<bool>> pendingClaims = new();
    static uint runtimeCounter;
    /// <summary>Set while applying something a remote machine decided, so the hooks don't echo it back.</summary>
    static int applyingRemote;
    public static bool ApplyingRemote => applyingRemote > 0;

    public static WorldEntity LocalAvatar { get; private set; }
    static uint localAvatarMapId;

    /// <summary>Number of entities spawned from the current map; set by the engine at map load.</summary>
    public static int MapEntityCount { get; internal set; }

    public static WorldEntity Find(uint netId)
    {
        if (netId == 0) return null;
        return registry.TryGetValue(netId, out var e) && !e.IsDespawned ? e : null;
    }

    static void ResetWorldState()
    {
        owners.Clear();
        dirty.Clear();
        claimed.Clear();
        pendingClaims.Clear();
        ResetGhosts();
        ResetBorrows();
        runtimeCounter = 0;
    }

    static int CountOwnedElsewhere() => registry.Values.Count(e => e.NetCategory == NetworkCategory.Hosted && !IsOwnedHere(e));

    #region Ownership
    public static byte OwnerOfId(uint id)
    {
        if (owners.TryGetValue(id, out var o)) return o.owner;
        if (IsAvatarId(id)) return (byte)(id & 0xFF);
        // Hosted objects with no owner record belong to the host (Dark: objnet.cpp:1346-1348).
        // Runtime spawns are owned by their creator until handed off.
        if (IsRuntimeId(id)) return CreatorOf(id);
        return HostSlot;
    }

    static bool OwnsId(uint id) => OwnerOfId(id) == LocalSlot;

    /// <summary>True if this machine runs the entity's logic. Always true outside a session.</summary>
    public static bool IsOwnedHere(WorldEntity e)
    {
        if (!Active || e == null) return true;
        if (e.NetCategory != NetworkCategory.Hosted || e.NetID == 0) return true;
        return OwnsId(e.NetID);
    }

    /// <summary>True if this entity is a ghost of an object owned by another machine.</summary>
    public static bool IsProxy(WorldEntity e) => !IsOwnedHere(e);

    public static byte OwnerOf(WorldEntity e) => e == null || e.NetID == 0 ? LocalSlot : OwnerOfId(e.NetID);

    static ushort SerialOf(uint id) => owners.TryGetValue(id, out var o) ? o.serial : (ushort)0;

    /// <summary>
    /// Hands an object we own to another machine. The new owner is broadcast with
    /// an increasing serial so stale handoffs are ignored (Dark: objnet.cpp:663-757).
    /// <paramref name="state"/> travels with the handoff so the new owner can pick up
    /// where we left off (AI state, Dark: ainetman.cpp:118-158, :531-570).
    /// </summary>
    public static bool GiveTo(WorldEntity e, byte newOwner, byte[] state = null)
    {
        if (!Active || e == null || e.NetID == 0 || e.NetCategory != NetworkCategory.Hosted) return false;
        if (!IsOwnedHere(e)) return false;
        if (newOwner == LocalSlot) return false;
        if (newOwner != HostSlot && GetPeer(newOwner) == null) return false;

        ushort serial = (ushort)(SerialOf(e.NetID) + 1);
        owners[e.NetID] = (newOwner, serial);

        var w = new NetWriter();
        w.Byte(newOwner);
        w.UShort(serial);
        WriteTransform(w, e);
        w.Blob(state);
        Broadcast(NetMsg.Ownership, e.NetID, w, true);

        OnOwnershipChanged(e, false, null);
        Log($"gave {Describe(e)} to slot {newOwner} (serial {serial})");
        return true;
    }

    static void OnOwnershipMessage(NetMessage m)
    {
        var r = m.Reader;
        byte newOwner = r.Byte();
        ushort serial = r.UShort();
        ReadTransform(r, out var pos, out var rot, out var vel);
        var state = r.Blob();

        ushort known = SerialOf(m.Object);
        if (owners.ContainsKey(m.Object) && (short)(serial - known) <= 0) return; // stale handoff

        bool wasMine = OwnsId(m.Object);
        owners[m.Object] = (newOwner, serial);

        var e = Find(m.Object);
        if (e == null) return;

        if (newOwner == LocalSlot)
        {
            // Start from the giver's latest view of the object.
            if (e.MoveParent == null && e.HeartbeatRate > 0)
            {
                e.Position = pos;
                e.Rotation = rot;
                e.Velocity = vel;
            }
            OnOwnershipChanged(e, true, state);
            Log($"now own {Describe(e)} (from slot {m.From}, serial {serial})");
        }
        else if (wasMine)
        {
            OnOwnershipChanged(e, false, null);
        }
    }

    static void OnOwnershipChanged(WorldEntity e, bool gained, byte[] state)
    {
        ForgetGhostState(e.NetID);
        if (gained) borrowPending.Remove(e.NetID);
        e.Controller?.OnNetOwnershipChanged(gained, state);
    }

    /// <summary>Host: everything a leaving player owned comes home.</summary>
    static void ReclaimFrom(byte slot)
    {
        foreach (var (id, o) in owners.ToArray())
        {
            if (o.owner != slot) continue;
            if (IsAvatarId(id)) { owners.Remove(id); continue; }
            ushort serial = (ushort)(o.serial + 1);
            owners[id] = (HostSlot, serial);
            var e = Find(id);
            var w = new NetWriter();
            w.Byte(HostSlot);
            w.UShort(serial);
            WriteTransform(w, e);
            w.Blob(null);
            Broadcast(NetMsg.Ownership, id, w, true);
            if (e != null) OnOwnershipChanged(e, true, null);
        }
        // Runtime objects created by the leaver default to it; claim them too.
        foreach (var e in registry.Values.ToArray())
        {
            if (!IsRuntimeId(e.NetID) || owners.ContainsKey(e.NetID) || CreatorOf(e.NetID) != slot) continue;
            owners[e.NetID] = (HostSlot, 1);
            var w = new NetWriter();
            w.Byte(HostSlot);
            w.UShort(1);
            WriteTransform(w, e);
            w.Blob(null);
            Broadcast(NetMsg.Ownership, e.NetID, w, true);
            OnOwnershipChanged(e, true, null);
        }
    }
    #endregion

    #region Entity lifecycle hooks (called from EntityManager)
    /// <summary>Called by EntityManager.SpawnEntity before the entity spawns.</summary>
    internal static void OnEntitySpawning(WorldEntity e)
    {
        if (!e.NetDefaultsApplied)
        {
            e.NetDefaultsApplied = true;
            ApplyEngineDefaults(e);
            NetHooks.ApplyEntityDefaults?.Invoke(e);
        }

        if (!Active || ApplyingRemote || e.NetID != 0) return;
        if (e.NetCategory != NetworkCategory.Hosted) return;
        if (MainEngine.Instance != null && MainEngine.Instance.IsLoading) return;
        if (IsClient && !InWorld) return;

        // A runtime object we create: we own it and announce it.
        runtimeCounter++;
        e.NetID = ((uint)(LocalSlot + 1) << 24) | (runtimeCounter & 0x00FFFFFF);
        e.NetAnnounceSpawn = true;
    }

    /// <summary>Called by EntityManager.SpawnEntity after the entity spawned.</summary>
    internal static void OnEntitySpawned(WorldEntity e)
    {
        if (e.NetID != 0) registry[e.NetID] = e;
        if (!e.NetAnnounceSpawn) return;
        e.NetAnnounceSpawn = false;
        if (!Active) return;

        var w = new NetWriter();
        WriteSpawn(w, e);
        Broadcast(NetMsg.Spawn, e.NetID, w, true);
        Log($"spawned {Describe(e)}");
    }

    /// <summary>Called by EntityManager.DespawnEntity.</summary>
    internal static void OnEntityDespawned(WorldEntity e)
    {
        if (e.NetID == 0) return;
        if (registry.TryGetValue(e.NetID, out var cur) && cur == e) registry.Remove(e.NetID);

        if (EntityManager.DespawningAll) return;
        if (e.NetCategory != NetworkCategory.Hosted || IsAvatarId(e.NetID)) return;
        if (e.NetID <= MaxMapNetID) despawnedMapEntities.Add(e.NetID);
        if (!Active || ApplyingRemote) return;

        if (IsOwnedHere(e))
        {
            Broadcast(NetMsg.Despawn, e.NetID, new NetWriter(), true);
        }
    }

    internal static void OnMapEntitiesCleared()
    {
        registry.Clear();
        despawnedMapEntities.Clear();
        LocalAvatar = null;
    }

    static void ApplyEngineDefaults(WorldEntity e)
    {
        // Mission objects default to Hosted: doors, buttons, movers, triggers and
        // map logic run on their owner only. Brush details stay local.
        var t = e.GetType();
        if (e is BrushEntity && t.Name != "FuncDetail")
            e.NetCategory = NetworkCategory.Hosted;
        else if (t.Namespace != null && t.Namespace.StartsWith("Engine.Entities.LogicEntities"))
            e.NetCategory = NetworkCategory.Hosted;
    }

    static void OnSpawnMessage(NetMessage m)
    {
        if (Find(m.Object) != null) return;
        if (!MainEngine.Instance.IsMapLoaded || (IsClient && !InWorld)) return;
        // A spawn that arrives mid-load would land in the map being torn down and keep freed
        // physics shapes (the session Load crash, 2026-10-22): drop it.
        if (MainEngine.Instance.IsLoading) { Log($"remote spawn #{m.Object:X8} dropped: map loading"); return; }
        var e = ReadSpawn(m.Reader, m.Object);
        if (e == null) return;
        Log($"remote spawn {Describe(e)} from slot {m.From}");
    }

    static void OnDespawnMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (m.Object <= MaxMapNetID) despawnedMapEntities.Add(m.Object);
        if (e == null) return;
        applyingRemote++;
        try { EntityManager.DespawnEntity(e); }
        finally { applyingRemote--; }
    }

    static void WriteSpawn(NetWriter w, WorldEntity e)
    {
        w.String(e.GetType().AssemblyQualifiedName);
        w.String(e.Name ?? "");
        var props = e.properties ?? Array.Empty<EntityProperty>();
        w.UShort((ushort)props.Length);
        foreach (var p in props) { w.String(p.Name ?? ""); w.String(p.Value ?? ""); }
        w.Vec3(e.WorldPosition);
        w.Quat(e.WorldRotation);
        w.Vec3(e.WorldScale);
        w.Vec3(e.Velocity);
        w.String(CaptureState(e));
    }

    static WorldEntity ReadSpawn(NetReader r, uint netId)
    {
        string typeName = r.String();
        string name = r.String();
        int nprops = r.UShort();
        var props = new EntityProperty[nprops];
        for (int i = 0; i < nprops; i++) props[i] = new EntityProperty { Name = r.String(), Value = r.String() };
        var pos = r.Vec3();
        var rot = r.Quat();
        var scale = r.Vec3();
        var vel = r.Vec3();
        string state = r.String();

        var type = Type.GetType(typeName);
        if (type == null) { Log($"unknown spawn type {typeName}"); return null; }

        var e = (WorldEntity)Activator.CreateInstance(type);
        e.NetID = netId;
        e.Name = string.IsNullOrEmpty(name) ? null : name;
        e.properties = props.Length > 0 ? props : null;
        e.Position = pos;
        e.Rotation = rot;
        e.Scale = scale;
        e.Velocity = vel;

        applyingRemote++;
        try { EntityManager.SpawnEntity(e, ParseState(state)); }
        finally { applyingRemote--; }
        return e;
    }
    #endregion

    #region State replication
    /// <summary>
    /// Captures the same per-entity state the save system stores (SaveValue fields,
    /// controller custom data, conditions). Doors, levers and AI health ride on it.
    /// </summary>
    static string CaptureState(WorldEntity e)
    {
        try
        {
            var data = e.CaptureCustomData();
            return data.vals == null ? "" : JsonConvert.SerializeObject(data.vals);
        }
        catch (Exception ex)
        {
            Log($"capture state of {Describe(e)} failed: {ex.Message}");
            return "";
        }
    }

    static CustomSaveData? ParseState(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        var vals = JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
        return new CustomSaveData { vals = vals };
    }

    /// <summary>Queue this owned entity's state for broadcast at the end of the frame.</summary>
    public static void MarkDirty(WorldEntity e)
    {
        if (!Active || e == null || e.NetID == 0 || e.NetCategory != NetworkCategory.Hosted) return;
        if (!IsOwnedHere(e) || IsAvatarId(e.NetID)) return;
        dirty.Add(e);
    }

    static void FlushDirty()
    {
        if (dirty.Count == 0) return;
        foreach (var e in dirty)
        {
            if (e.IsDespawned || !IsOwnedHere(e)) continue;
            var w = new NetWriter();
            w.String(CaptureState(e));
            // Owner broadcasts changes to its networked properties (Dark: property.cpp:427-428, :1072-1079).
            Broadcast(NetMsg.EntityState, e.NetID, w, true);
        }
        dirty.Clear();
    }

    static void OnEntityStateMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (e == null) return;
        string json = m.Reader.String();
        ApplyState(e, json);
    }

    static void ApplyState(WorldEntity e, string json)
    {
        var data = ParseState(json);
        if (data == null) return;
        applyingRemote++;
        try { e.RestoreCustomData(data); }
        catch (Exception ex) { Log($"apply state to {Describe(e)} failed: {ex.Message}"); }
        finally { applyingRemote--; }
    }
    #endregion

    #region Requests to the owner
    /// <summary>
    /// A machine never changes an object it doesn't own; it asks the owner
    /// (Dark: property.cpp:735-743). Called from WorldEntity.CallInput.
    /// Returns true if the input was sent away and must not run here.
    /// </summary>
    internal static bool RouteInput(WorldEntity target, string input, string data, WorldEntity from)
    {
        if (!Active || ApplyingRemote) return false;
        if (target.NetCategory != NetworkCategory.Hosted || target.NetID == 0) return false;
        if (IsOwnedHere(target)) return false;

        // Frobs and entity I/O run on the owner (Dark: frobctrl.cpp:112-176, scrptnet.cpp:117-134).
        var w = new NetWriter();
        w.String(input ?? "");
        w.String(data ?? "");
        w.UInt(NetIdOf(from));
        SendToOwner(NetMsg.Input, target.NetID, w, true);
        Log($"input {input} on {Describe(target)} -> owner slot {OwnerOf(target)}");
        return true;
    }

    /// <summary>After an input ran on an owned Hosted entity: replicate whatever it changed.</summary>
    internal static void AfterInput(WorldEntity target)
    {
        if (!Active || target.NetCategory != NetworkCategory.Hosted) return;
        MarkDirty(target);
    }

    static void OnInputMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (e == null) return;
        var r = m.Reader;
        string input = r.String();
        string data = r.String();
        var from = Find(r.UInt());
        Log($"remote input {input} on {Describe(e)} from slot {m.From}");
        e.CallInput(input, string.IsNullOrEmpty(data) ? "" : data, from);
    }

    /// <summary>
    /// An owner firing an output at a local-only entity (an effect) fires it on
    /// every machine, the way owners play and broadcast sounds (Dark: psnd.cpp:800-862).
    /// </summary>
    internal static void OnOutputToLocalTarget(WorldEntity source, WorldEntity target, string input, string data, WorldEntity from)
    {
        if (!Active || ApplyingRemote || source == null || target == null) return;
        if (source.NetCategory != NetworkCategory.Hosted || !IsOwnedHere(source)) return;
        if (target.NetCategory != NetworkCategory.LocalOnly || target.NetID == 0 || target.NetID > MaxMapNetID) return;

        var w = new NetWriter();
        w.String(input ?? "");
        w.String(data ?? "");
        w.UInt(NetIdOf(from));
        Broadcast(NetMsg.BroadcastInput, target.NetID, w, true);
    }

    static void OnBroadcastInputMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (e == null) return;
        var r = m.Reader;
        string input = r.String();
        string data = r.String();
        var from = Find(r.UInt());
        applyingRemote++;
        try { e.CallInput(input, data, from); }
        finally { applyingRemote--; }
    }

    /// <summary>True if this entity's outputs should not fire here (a proxy: its owner fires them).</summary>
    internal static bool SuppressOutputs(WorldEntity e) => Active && e.NetCategory == NetworkCategory.Hosted && !IsOwnedHere(e);

    public static uint NetIdOf(WorldEntity e) => e == null || e.IsDespawned ? 0 : e.NetID;

    static bool IsNetworked(WorldEntity e) => e != null && e.NetID != 0 && e.NetCategory == NetworkCategory.Hosted;

    /// <summary>
    /// Damage: whoever owns the attacker decides the hit and sends it to the victim's owner
    /// (Dark: drkcmbat.cpp:196-315). Returns true if the damage must not be applied here.
    /// Local-only attackers (hazards every machine simulates) only hurt what this machine owns.
    /// </summary>
    internal static bool RouteDamage(WorldEntity target, DamageInfo info)
    {
        if (!Active || ApplyingRemote) return false;

        var attacker = info.from;
        bool attackerNetworked = IsNetworked(attacker);
        bool attackerOwnedHere = !attackerNetworked || IsOwnedHere(attacker);

        if (IsOwnedHere(target))
        {
            // A proxy's replayed shot never decides anything; its owner already did.
            return attackerNetworked && !attackerOwnedHere;
        }

        // Target lives elsewhere.
        if (!attackerNetworked || !attackerOwnedHere) return true;

        var w = new NetWriter();
        w.UInt(NetIdOf(attacker));
        w.Int(info.damage);
        w.Int(info.damageType);
        w.Bool(info.hitLocation.HasValue);
        if (info.hitLocation.HasValue) w.Vec3(info.hitLocation.Value);
        SendToOwner(NetMsg.Damage, target.NetID, w, true);
        return true;
    }

    static void OnDamageMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (e == null) return;
        var r = m.Reader;
        var info = new DamageInfo
        {
            from = Find(r.UInt()),
            damage = r.Int(),
            damageType = r.Int(),
        };
        if (r.Bool()) info.hitLocation = r.Vec3();
        Log($"damage {info.damage} to {Describe(e)} from slot {m.From}");
        applyingRemote++;
        try { e.TakeDamage(info); }
        finally { applyingRemote--; }
    }

    /// <summary>
    /// Ask the owner for exclusive use of an object (loot). The owner marks it claimed so two
    /// thieves can't both take it, and answers; the winner gets <paramref name="onResult"/>(true)
    /// (Dark: drkinvui.cpp:864-960). Owned here: decided immediately.
    /// </summary>
    public static void RequestClaim(WorldEntity e, Action<bool> onResult)
    {
        if (!Active || e.NetID == 0 || e.NetCategory != NetworkCategory.Hosted)
        {
            onResult(true);
            return;
        }
        if (IsOwnedHere(e))
        {
            onResult(claimed.Add(e.NetID));
            return;
        }
        if (pendingClaims.ContainsKey(e.NetID)) return;
        pendingClaims[e.NetID] = onResult;
        SendToOwner(NetMsg.ClaimRequest, e.NetID, new NetWriter(), true);
        Log($"claim request for {Describe(e)}");
    }

    public static bool IsClaimed(WorldEntity e) => e != null && claimed.Contains(e.NetID);

    static void OnClaimRequest(NetMessage m)
    {
        bool granted = Find(m.Object) != null && claimed.Add(m.Object);
        var w = new NetWriter();
        w.Bool(granted);
        Send(NetMsg.ClaimReply, m.From, m.Object, w, true);
        Log($"claim on {m.Object:X8} by slot {m.From}: {(granted ? "granted" : "denied")}");
    }

    static void OnClaimReply(NetMessage m)
    {
        bool granted = m.Reader.Bool();
        if (pendingClaims.Remove(m.Object, out var cb))
        {
            Log($"claim on {m.Object:X8} {(granted ? "granted" : "denied")}");
            cb(granted);
        }
    }
    #endregion

    #region Local avatar
    /// <summary>The game calls this when the local player's character spawns.</summary>
    public static void RegisterLocalAvatar(WorldEntity e)
    {
        LocalAvatar = e;
        localAvatarMapId = e.NetID;
        AdoptLocalAvatar();
    }

    static void AdoptLocalAvatar()
    {
        var e = LocalAvatar;
        if (e == null || e.IsDespawned || !Active || LocalSlot == ToAll) return;
        if (e.NetID != 0 && registry.TryGetValue(e.NetID, out var cur) && cur == e) registry.Remove(e.NetID);
        e.NetID = AvatarNetID(LocalSlot);
        e.NetCategory = NetworkCategory.Hosted;
        e.HeartbeatRate = AvatarHeartbeatRate;
        registry[e.NetID] = e;
    }

    static void RestoreLocalAvatarId()
    {
        var e = LocalAvatar;
        if (e == null) return;
        if (registry.TryGetValue(e.NetID, out var cur) && cur == e) registry.Remove(e.NetID);
        e.NetID = localAvatarMapId;
        e.NetCategory = NetworkCategory.LocalOnly;
        if (e.NetID != 0) registry[e.NetID] = e;
    }

    /// <summary>The ID a save keeps for an entity: the local player's map ID (its avatar ID is per machine), else its NetID.</summary>
    public static uint SaveNetIdOf(WorldEntity e) => e != null && e == LocalAvatar && Active ? localAvatarMapId : e?.NetID ?? 0;

    #region Session Load (docs/design-rulings.md, Multiplayer, Save / Load)
    static bool sessionLoad;
    static readonly HashSet<byte> sessionLoadKeep = new();

    /// <summary>
    /// The next save load is a session-wide Load: every machine named in <paramref name="slotsLoadingThemselves"/>
    /// loads the same save itself (its entities keep their network IDs), so the world is rebuilt
    /// in place. On the host, any other player (one who joined after the save) is welcomed again
    /// once it's loaded: a fresh snapshot and the bathroom.
    /// </summary>
    public static void PrepareSessionLoad(IEnumerable<byte> slotsLoadingThemselves)
    {
        if (!Active) return;
        sessionLoad = true;
        sessionLoadKeep.Clear();
        foreach (var s in slotsLoadingThemselves) sessionLoadKeep.Add(s);
    }

    /// <summary>Called by the save system once a loaded save's entities have spawned.</summary>
    public static void OnSaveRestored()
    {
        if (!Active || !sessionLoad) return;
        sessionLoad = false;

        // New runtime objects must not reuse an ID the save brought back.
        foreach (var id in registry.Keys)
            if (IsRuntimeId(id) && CreatorOf(id) == LocalSlot) runtimeCounter = Math.Max(runtimeCounter, id & 0x00FFFFFF);
        // Map entities the save doesn't have were gone when it was cast.
        for (uint id = 1; id <= (uint)MapEntityCount; id++)
            if (!registry.ContainsKey(id)) despawnedMapEntities.Add(id);

        foreach (var p in Peers.ToList())
        {
            if (p.Slot == LocalSlot) continue;
            p.AvatarGhost = null;   // despawned with the old world
            if (IsHost && p.Slot != HostSlot && !sessionLoadKeep.Contains(p.Slot))
            {
                p.InWorld = false;
                SendWelcome(p);
                Log($"'{p.Name}' (slot {p.Slot}) isn't in the save: welcomed again");
                continue;
            }
            if (p.InWorld || p.Slot == HostSlot) SpawnAvatarGhost(p);
        }
        Log($"session load restored: {registry.Count} entities");
        NetHooks.SessionLoaded?.Invoke();
    }
    #endregion

    /// <summary>Players: 100 ms minimum between heartbeats (Dark: ghostsnd.cpp:272-281).</summary>
    public const float AvatarHeartbeatRate = 0.1f;
    /// <summary>Physics objects: 250 ms.</summary>
    public const float ObjectHeartbeatRate = 0.25f;
    /// <summary>AI: 500 ms.</summary>
    public const float AIHeartbeatRate = 0.5f;

    /// <summary>Called by the game for a ghost it created in <see cref="NetHooks.CreateAvatarGhost"/>.</summary>
    public static void SetupAvatarGhost(WorldEntity ghost, byte slot)
    {
        ghost.NetID = AvatarNetID(slot);
        ghost.NetCategory = NetworkCategory.Hosted;
        ghost.HeartbeatRate = AvatarHeartbeatRate;
        ghost.NetDefaultsApplied = true;
    }
    #endregion

    static void WriteTransform(NetWriter w, WorldEntity e)
    {
        w.Vec3(e?.Position ?? Vector3.Zero);
        w.Quat(e?.Rotation ?? Quaternion.Identity);
        w.Vec3(e?.Velocity ?? Vector3.Zero);
    }

    static void ReadTransform(NetReader r, out Vector3 pos, out Quaternion rot, out Vector3 vel)
    {
        pos = r.Vec3();
        rot = r.Quat();
        vel = r.Vec3();
    }

    public static string Describe(WorldEntity e)
    {
        if (e == null) return "<none>";
        string name = string.IsNullOrEmpty(e.Name) ? "" : $" '{e.Name}'";
        return $"{e.GetType().Name}{name} #{e.NetID:X8}";
    }

    static void PrintEntities(string filter)
    {
        int n = 0;
        foreach (var (id, e) in registry.OrderBy(k => k.Key))
        {
            if (e.NetCategory != NetworkCategory.Hosted) continue;
            if (filter != null && !e.GetType().Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                               && !(e.Name ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            string where = IsOwnedHere(e) ? "owned here" : $"proxy of slot {OwnerOf(e)}";
            string hb = e.HeartbeatRate > 0 ? $" hb {e.HeartbeatRate * 1000:0}ms" : "";
            Log($"  {Describe(e)} {where}{hb} pos {e.WorldPosition.X:0.0},{e.WorldPosition.Y:0.0},{e.WorldPosition.Z:0.0}");
            n++;
        }
        Log($"{n} hosted entities listed, {despawnedMapEntities.Count} map entities despawned");
    }

    static void RegisterEntityHandlers()
    {
        Register(NetMsg.Heartbeat, OnHeartbeatMessage);
        Register(NetMsg.EntityState, OnEntityStateMessage);
        Register(NetMsg.Spawn, OnSpawnMessage);
        Register(NetMsg.Despawn, OnDespawnMessage);
        Register(NetMsg.Ownership, OnOwnershipMessage);
        Register(NetMsg.TakeOverRequest, OnTakeOverRequest);
        Register(NetMsg.TakeOverReply, OnTakeOverReply);
        Register(NetMsg.Input, OnInputMessage);
        Register(NetMsg.BroadcastInput, OnBroadcastInputMessage);
        Register(NetMsg.Damage, OnDamageMessage);
        Register(NetMsg.ClaimRequest, OnClaimRequest);
        Register(NetMsg.ClaimReply, OnClaimReply);
    }
}
