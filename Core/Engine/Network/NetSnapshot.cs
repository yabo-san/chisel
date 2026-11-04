using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Engine.Network;

/// <summary>
/// The world snapshot a joiner gets after loading the host's map
/// (docs/netcode-plan.md, section 8). It carries, for every Hosted entity, the
/// same per-entity state the save system captures (transform plus
/// CaptureCustomData, see SaveManager.CaptureCurrentMapState), which map
/// entities no longer exist, runtime spawns, and who owns what.
/// </summary>
public static partial class Net
{
    static void SendSnapshot(NetPeer peer)
    {
        var w = new NetWriter();

        w.Int(despawnedMapEntities.Count);
        foreach (var id in despawnedMapEntities) w.UInt(id);

        var ownerList = owners.Where(o => !IsAvatarId(o.Key)).ToList();
        w.Int(ownerList.Count);
        foreach (var (id, o) in ownerList) { w.UInt(id); w.Byte(o.owner); w.UShort(o.serial); }

        var hosted = registry.Values
            .Where(e => !e.IsDespawned && e.NetCategory == NetworkCategory.Hosted && !IsAvatarId(e.NetID))
            .ToList();
        w.Int(hosted.Count);
        foreach (var e in hosted)
        {
            w.UInt(e.NetID);
            bool runtime = IsRuntimeId(e.NetID);
            w.Bool(runtime);
            if (runtime)
            {
                WriteSpawn(w, e);
            }
            else
            {
                w.Vec3(e.Position);
                w.Quat(e.Rotation);
                w.Vec3(e.Velocity);
                w.String(CaptureState(e));
            }
        }

        Send(NetMsg.Snapshot, peer.Slot, 0, w, true);
        Log($"sent snapshot to slot {peer.Slot}: {hosted.Count} hosted entities, {despawnedMapEntities.Count} gone, {ownerList.Count} owner records, {w.Length} bytes");
    }

    static void OnSnapshot(NetMessage m)
    {
        if (IsHost) return;
        var r = m.Reader;

        applyingRemote++;
        int applied = 0, spawned = 0, removed = 0;
        try
        {
            int nGone = r.Int();
            for (int i = 0; i < nGone; i++)
            {
                uint id = r.UInt();
                despawnedMapEntities.Add(id);
                var e = Find(id);
                if (e != null) { EntityManager.DespawnEntity(e); removed++; }
            }

            int nOwners = r.Int();
            for (int i = 0; i < nOwners; i++)
            {
                uint id = r.UInt();
                byte owner = r.Byte();
                ushort serial = r.UShort();
                owners[id] = (owner, serial);
            }

            int n = r.Int();
            for (int i = 0; i < n; i++)
            {
                uint id = r.UInt();
                bool runtime = r.Bool();
                if (runtime)
                {
                    if (Find(id) != null)
                    {
                        // Already here (shouldn't happen on a fresh map); skip its record.
                        ReadSpawnSkip(r);
                        continue;
                    }
                    if (ReadSpawn(r, id) != null) spawned++;
                    continue;
                }

                var pos = r.Vec3();
                var rot = r.Quat();
                var vel = r.Vec3();
                string state = r.String();
                var ent = Find(id);
                if (ent == null) continue;

                if (!(ent is BrushEntity) && ent.MoveParent == null)
                {
                    ent.Position = pos;
                    ent.Rotation = rot;
                    ent.Velocity = vel;
                }
                ApplyState(ent, state);
                applied++;
            }
        }
        finally
        {
            applyingRemote--;
        }

        InWorld = true;
        Log($"snapshot applied: {applied} updated, {spawned} spawned, {removed} removed, {owners.Count} owner records");

        AdoptLocalAvatar();
        NetHooks.EnteredWorld?.Invoke(pendingCharState);
        pendingCharState = null;

        foreach (var p in Peers)
            if (p.Slot != LocalSlot && p.InWorld) SpawnAvatarGhost(p);
    }

    static void ReadSpawnSkip(NetReader r)
    {
        r.String(); r.String();
        int np = r.UShort();
        for (int i = 0; i < np; i++) { r.String(); r.String(); }
        r.Vec3(); r.Quat(); r.Vec3(); r.Vec3();
        r.String();
    }
}
