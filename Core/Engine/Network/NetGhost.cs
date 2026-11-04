using Engine.Entities;
using Engine.Physics;
using Microsoft.Xna.Framework;
using Rockwall;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Engine.Network;

/// <summary>
/// Ghosts: moving objects owned elsewhere (Dark: src/sim/ghost*.cpp).
///
/// The owner and every receiver run the same predictor. The owner sends a
/// heartbeat only when reality drifts away from the prediction, or when
/// something discrete changes (Dark: ghostsnd.cpp:384-762, forced cases
/// :544-651), never more often than the entity's HeartbeatRate. Discrete
/// changes go reliable; plain movement goes unreliable.
/// </summary>
public static partial class Net
{
    const byte HbAirborne = 1;
    const byte HbStopped = 2;
    const float StopSpeed = 0.05f;
    const float AngleThresholdRadians = 0.17f; // ~10 degrees
    const float VelocityThreshold = 1.0f;
    const double KeepAliveSeconds = 5.0;
    const float SnapDistance = 2.5f;

    sealed class GhostSend
    {
        public bool HasSent;
        public ushort Seq;
        public double T;
        public Vector3 Pos, Vel;
        public Quaternion Rot;
        public bool Airborne, Stopped;
        public int Discrete;
    }

    sealed class GhostRecv
    {
        public bool Has;
        public ushort Seq;
        public double T;
        public Vector3 Pos, Vel;
        public Quaternion Rot;
        public bool Airborne;
        public bool Stopped;
        public bool Snapped;
    }

    static readonly Dictionary<uint, GhostSend> ghostSend = new();
    static readonly Dictionary<uint, GhostRecv> ghostRecv = new();
    static readonly Stopwatch netClock = Stopwatch.StartNew();
    static double NetTime => netClock.Elapsed.TotalSeconds;
    public static long HeartbeatsSent, HeartbeatsReceived;

    static void ResetGhosts()
    {
        ghostSend.Clear();
        ghostRecv.Clear();
    }

    static void ForgetGhostState(uint id)
    {
        ghostSend.Remove(id);
        ghostRecv.Remove(id);
    }

    static bool UsesGravity(WorldEntity e) => e.IsSimulated && !e.IsKinematic && !e.IgnoreGravity;

    /// <summary>Shared predictor: where the last heartbeat says the object is now.</summary>
    static Vector3 Predict(Vector3 pos, Vector3 vel, bool airborne, double dt, out Vector3 predictedVel)
    {
        dt = Math.Clamp(dt, 0, 1.0);
        float t = (float)dt;
        predictedVel = vel;
        if (airborne)
        {
            float g = PhysicsEngine.GravityPerSecond;
            predictedVel.Y += g * t;
            return pos + vel * t + new Vector3(0, 0.5f * g * t * t, 0);
        }
        return pos + vel * t;
    }

    #region Frame hooks
    /// <summary>Before entities update: steer proxies toward their prediction.</summary>
    public static void PreUpdate()
    {
        if (!Active) return;
        if (!MainEngine.Instance.IsMapLoaded || (IsClient && !InWorld)) return;

        UpdateBorrows();

        double now = NetTime;
        float frameDt = MainEngine.PreviousFrameDelta;
        foreach (var e in registry.Values)
        {
            if (e.IsDespawned || e.HeartbeatRate <= 0 || IsOwnedHere(e)) continue;
            if (borrowPending.ContainsKey(e.NetID)) continue; // we're pushing it locally while we ask for it
            if (!ghostRecv.TryGetValue(e.NetID, out var rs) || !rs.Has) continue;
            SteerProxy(e, rs, now, frameDt);
        }
    }

    /// <summary>After physics: send heartbeats for owned ghosted entities, replicate dirty state, flush.</summary>
    public static void LateUpdate()
    {
        if (!Active) return;
        if (MainEngine.Instance.IsMapLoaded && (IsHost || InWorld))
        {
            double now = NetTime;
            foreach (var e in registry.Values)
            {
                if (e.IsDespawned || e.HeartbeatRate <= 0 || e.NetCategory != NetworkCategory.Hosted) continue;
                if (!IsOwnedHere(e)) continue;
                SendHeartbeatIfNeeded(e, now);
            }
            FlushDirty();
        }
        Flush();
    }
    #endregion

    #region Sender
    static void SendHeartbeatIfNeeded(WorldEntity e, double now)
    {
        if (!ghostSend.TryGetValue(e.NetID, out var gs)) ghostSend[e.NetID] = gs = new GhostSend();

        var pos = e.WorldPosition;
        var vel = e.Velocity;
        var rot = e.WorldRotation;
        bool airborne = !e.IsOnGround && UsesGravity(e);
        bool stopped = vel.LengthSquared() < StopSpeed * StopSpeed;
        int discrete = e.Controller?.NetGhostDiscreteState() ?? 0;

        bool reliable = false;
        bool send = false;

        if (!gs.HasSent || discrete != gs.Discrete || (stopped && !gs.Stopped))
        {
            // First heartbeat, a discrete change (mode, animation, weapon), or coming to rest:
            // forced and guaranteed (Dark: ghostsnd.cpp:544-651).
            send = true;
            reliable = true;
        }
        else if (now - gs.T >= e.HeartbeatRate)
        {
            var predicted = Predict(gs.Pos, gs.Vel, gs.Airborne, now - gs.T, out var predictedVel);
            float posErr = Vector3.Distance(predicted, pos);
            float velErr = Vector3.Distance(predictedVel, vel);
            float angErr = AngleBetween(gs.Rot, rot);

            if (posErr > GhostPosThreshold || velErr > VelocityThreshold || angErr > AngleThresholdRadians)
                send = true;
            else if (now - gs.T > KeepAliveSeconds)
                send = true;
        }

        if (!send) return;

        gs.HasSent = true;
        gs.Seq++;
        gs.T = now;
        gs.Pos = pos;
        gs.Vel = stopped ? Vector3.Zero : vel;
        gs.Rot = rot;
        gs.Airborne = airborne;
        gs.Stopped = stopped;
        gs.Discrete = discrete;

        // The heartbeat: position, velocity, orientation, mode, plus whatever the
        // controller adds (animation, held weapon, look angles). Dark: ghosttyp.h:93-107.
        var w = new NetWriter();
        w.UShort(gs.Seq);
        byte flags = 0;
        if (airborne) flags |= HbAirborne;
        if (stopped) flags |= HbStopped;
        w.Byte(flags);
        w.Vec3(gs.Pos);
        w.Vec3(gs.Vel);
        w.Quat(gs.Rot);
        w.Int(discrete);
        var extra = new NetWriter();
        e.Controller?.NetWriteGhost(extra);
        w.UShort((ushort)extra.Length);
        if (extra.Length > 0) w.Bytes(extra.Segment.AsSpan());

        Broadcast(NetMsg.Heartbeat, e.NetID, w, reliable);
        HeartbeatsSent++;
    }

    static float AngleBetween(Quaternion a, Quaternion b)
    {
        float d = MathF.Abs(Quaternion.Dot(a, b));
        return 2f * MathF.Acos(MathF.Min(1f, d));
    }
    #endregion

    #region Receiver
    static void OnHeartbeatMessage(NetMessage m)
    {
        var e = Find(m.Object);
        if (e == null || IsOwnedHere(e)) return;
        if (borrowPending.ContainsKey(e.NetID)) return;

        var r = m.Reader;
        ushort seq = r.UShort();
        byte flags = r.Byte();
        var pos = r.Vec3();
        var vel = r.Vec3();
        var rot = r.Quat();
        int discrete = r.Int();
        int extraLen = r.UShort();

        if (!ghostRecv.TryGetValue(e.NetID, out var rs)) ghostRecv[e.NetID] = rs = new GhostRecv();

        // Older than what we have: drop (Dark: ghostrcv.cpp:126-171).
        if (rs.Has && (short)(seq - rs.Seq) <= 0) return;

        HeartbeatsReceived++;
        rs.Seq = seq;
        rs.T = NetTime;
        rs.Pos = pos;
        rs.Vel = vel;
        rs.Rot = rot;
        rs.Airborne = (flags & HbAirborne) != 0;
        rs.Stopped = (flags & HbStopped) != 0;
        bool first = !rs.Has;
        rs.Has = true;

        if (first)
        {
            // First packet: snap (Dark: ghostrcv.cpp:349-425).
            SnapProxy(e, rs);
        }

        if (extraLen > 0 || e.Controller != null)
        {
            var extraReader = extraLen > 0 ? new NetReader(r.Bytes(extraLen), 0, extraLen) : new NetReader(Array.Empty<byte>(), 0, 0);
            e.Controller?.NetReadGhost(extraReader, discrete);
        }
    }

    static void SnapProxy(WorldEntity e, GhostRecv rs)
    {
        if (e.MoveParent != null) return;
        e.Position = rs.Pos;
        e.Rotation = rs.Rot;
        e.Velocity = rs.Vel;
        rs.Snapped = true;
    }

    static void SteerProxy(WorldEntity e, GhostRecv rs, double now, float frameDt)
    {
        if (e.MoveParent != null) return;

        var predicted = Predict(rs.Pos, rs.Vel, rs.Airborne, now - rs.T, out var predictedVel);

        // Don't predict through walls: cast from the last known spot (Dark: ghostphy.cpp:545-570).
        var travel = predicted - rs.Pos;
        float travelLen = travel.Length();
        if (travelLen > 0.01f && BSPRoot.Nodes != null)
        {
            var hit = BSPRoot.TraceRay(new Ray(rs.Pos, travel / travelLen), travelLen);
            if (hit.Hit) predicted = hit.Point - travel / travelLen * 0.05f;
        }

        var offset = predicted - e.Position;
        bool driven = !e.IsSimulated || e.IsKinematic;

        if (offset.Length() > SnapDistance)
        {
            e.Position = predicted;
            e.Velocity = predictedVel;
        }
        else if (driven)
        {
            // Kinematic ghosts (player characters): ease the position, keep velocity for animation.
            float k = 1f - MathF.Exp(-frameDt * 12f);
            e.Position += offset * k;
            e.Velocity = rs.Stopped ? Vector3.Zero : predictedVel;
        }
        else
        {
            // Physical ghosts: steer the local body toward the prediction,
            // velocity = desired + 2 x offset (Dark: ghostphy.cpp:518-580).
            e.Velocity = (rs.Stopped ? Vector3.Zero : predictedVel) + offset * 2f;
        }

        float rk = 1f - MathF.Exp(-frameDt * 12f);
        e.Rotation = Quaternion.Slerp(e.Rotation, rs.Rot, rk);
    }
    #endregion

    #region Borrowing pushables (Dark: src/physics/phnet.cpp:547-815)
    static readonly Dictionary<uint, double> borrowPending = new(); // id -> time requested
    static readonly Dictionary<uint, double> borrowed = new();      // id -> last contact time
    static readonly HashSet<uint> held = new();
    const double ReturnAfterSeconds = 0.75;
    const double PendingGiveUpSeconds = 2.0;

    static void ResetBorrows()
    {
        borrowPending.Clear();
        borrowed.Clear();
        held.Clear();
    }

    static bool CanBorrow(WorldEntity e)
    {
        if (e == null || e.IsDespawned) return false;
        if (e.NetCategory != NetworkCategory.Hosted || e.NetID == 0 || e.HeartbeatRate <= 0) return false;
        if (IsAvatarId(e.NetID)) return false;        // never another player
        if (e.Controller is AIAgent) return false;     // never AI (Dark: ObjIsAI)
        if (e is BrushEntity) return false;            // never doors or movers
        if (e.NoBorrow) return false;
        if (!e.IsSimulated || e.IsKinematic) return false; // location-controlled
        return true;
    }

    static void UpdateBorrows()
    {
        var avatar = LocalAvatar;
        if (avatar == null || avatar.IsDespawned || !avatar.PhysicsBodyID.IsValid) return;
        double now = NetTime;

        var touching = new HashSet<uint>();
        if (PhysicsEngine.ContactInfo.TryGetValue(avatar.PhysicsBodyID, out var contacts))
        {
            foreach (var c in contacts.Values)
            {
                if (!PhysicsEngine.BodyMapper.TryGetValue(c.other, out var other)) continue;
                if (!CanBorrow(other)) continue;
                touching.Add(other.NetID);
            }
        }
        foreach (var id in held) touching.Add(id);

        // New contact with a proxy pushable: ask its owner for it.
        foreach (var id in touching)
        {
            var e = Find(id);
            if (e == null) continue;
            if (IsOwnedHere(e))
            {
                if (borrowed.ContainsKey(id)) borrowed[id] = now;
                continue;
            }
            if (borrowPending.ContainsKey(id)) continue;
            borrowPending[id] = now;
            SendToOwner(NetMsg.TakeOverRequest, id, new NetWriter(), true);
            Log($"contact with {Describe(e)}: asking slot {OwnerOf(e)} to lend it");
        }

        // Contact ended: give borrowed objects back to the world host.
        foreach (var (id, lastTouch) in borrowed.ToArray())
        {
            if (touching.Contains(id)) continue;
            if (now - lastTouch < ReturnAfterSeconds) continue;
            borrowed.Remove(id);
            var e = Find(id);
            if (e != null && IsOwnedHere(e) && !IsHost)
            {
                Log($"contact with {Describe(e)} ended: returning it to the host");
                GiveTo(e, HostSlot);
            }
        }

        // A request that never came back: stop waiting and let ghost updates through again.
        foreach (var (id, t) in borrowPending.ToArray())
        {
            if (!touching.Contains(id) && now - t > PendingGiveUpSeconds)
                borrowPending.Remove(id);
        }
    }

    static void OnTakeOverRequest(NetMessage m)
    {
        var e = Find(m.Object);
        // Only hand it over if we still own it and it may be borrowed (Dark: phnet.cpp:684-728).
        bool permit = e != null && IsOwnedHere(e) && CanBorrow(e) && !held.Contains(e.NetID);
        if (permit) permit = GiveTo(e, m.From);
        if (permit) borrowed.Remove(m.Object);

        var w = new NetWriter();
        w.Bool(permit);
        Send(NetMsg.TakeOverReply, m.From, m.Object, w, true);
    }

    static void OnTakeOverReply(NetMessage m)
    {
        bool permit = m.Reader.Bool();
        var e = Find(m.Object);
        if (borrowPending.Remove(m.Object))
        {
            if (permit)
            {
                borrowed[m.Object] = NetTime;
                Log($"borrowed {Describe(e)}");
            }
            else
            {
                Log($"borrow of {m.Object:X8} denied");
            }
        }
        else if (permit && e != null && IsOwnedHere(e) && !IsHost)
        {
            // We stopped wanting it before the answer arrived (Dark: phnet.cpp:628-651).
            GiveTo(e, HostSlot);
        }
    }

    /// <summary>
    /// Keep an object borrowed while the player carries it, even without physical
    /// contact (Dark: PhysNetDiscardBorrow, phnet.cpp:605-611).
    /// </summary>
    public static void SetHeld(WorldEntity e, bool isHeld)
    {
        if (e == null || e.NetID == 0) return;
        if (isHeld) held.Add(e.NetID);
        else held.Remove(e.NetID);
    }
    #endregion
}
