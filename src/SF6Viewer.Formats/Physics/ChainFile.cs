using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SF6Viewer.Formats.Physics;

/// <summary>Physics settings shared by chain groups (gravity, damping, spring back to the animated pose).</summary>
public sealed record ChainSetting(
    uint Id, Vector3 Gravity, float Damping, float SecondDamping, float SpringForce, float SpringLimitRate,
    float MotionForce, float ReduceSelfDistanceRate, float Friction, float CoefOfExternalForces, float VelocityLimit, float Hardness);

/// <summary>A wobbly single bone (bust, belt pouch): spring and damping inside a box/sphere range.</summary>
public sealed record ChainJiggle(Vector3 Range, Vector3 RangeOffset, uint RangeShape, float SpringForce, float GravityCoef, float Damping);

public sealed record ChainNode(
    Quaternion AngleLimitDirection, float AngleLimitRad, float AngleLimitDistance, float CollisionRadius,
    uint AttrFlags, uint ConstraintJointHash, byte AngleMode, byte CollisionShape, byte AttachType, byte RotationType, float GravityCoef, ChainJiggle? Jiggle);

/// <summary>One simulated strand: the terminate (tip) bone and its <see cref="Nodes"/>.Count-1 parents, listed root first.</summary>
public sealed record ChainGroup(string TerminateNodeName, uint TerminateNodeHash, int SettingId, uint AttrFlags, IReadOnlyList<ChainNode> Nodes);

/// <summary>Collision shape on a body bone: a sphere (pair = 0) or capsule from joint+pos to pairJoint+pairPos.</summary>
public sealed record ChainCollision(
    uint JointHash, uint PairJointHash, Vector3 Position, Vector3 PairPosition, Quaternion RotationOffset,
    float Radius, float EndRadius, byte Shape);

/// <summary>RE Engine ".chain" physics file (SF6 uses version 52). Layout from NSACloud's RE-Chain-Editor.</summary>
public sealed class ChainFile
{
    public const uint Magic = 0x6E616863;     // "chan"
    public uint Version { get; private set; }
    public float CalculateStepTime { get; private set; }
    public List<ChainSetting> Settings { get; } = [];
    public List<ChainGroup> Groups { get; } = [];
    public List<ChainCollision> Collisions { get; } = [];

    public ChainSetting? SettingFor(ChainGroup g) => Settings.FirstOrDefault(s => s.Id == (uint)g.SettingId) ?? Settings.FirstOrDefault();

    public static ChainFile Read(byte[] d)
    {
        uint U32(long o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)o));
        int I32(long o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)o));
        long I64(long o) => BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan((int)o));
        float F(long o) => BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)o));
        Vector3 V3(long o) => new(F(o), F(o + 4), F(o + 8));
        Quaternion Q(long o) => new(F(o), F(o + 4), F(o + 8), F(o + 12));
        string Str(long o)
        {
            if (o <= 0 || o >= d.Length) return "";
            int end = (int)o;
            while (end + 1 < d.Length && (d[end] != 0 || d[end + 1] != 0)) end += 2;
            return Encoding.Unicode.GetString(d, (int)o, end - (int)o);
        }

        var f = new ChainFile { Version = U32(0) };
        if (U32(4) != Magic) throw new InvalidDataException("Not a chain file");
        int v = (int)f.Version;
        if (v < 48) throw new NotSupportedException($"Chain version {v} not supported");
        int settingSize = v >= 52 ? 176 : 168, groupSize = v >= 52 ? 120 : 112;

        long p = 16;
        p += 8;                                   // collision attribute asset
        long collisionOff = I64(p); p += 8;
        p += 8;                                   // extra data
        long groupOff = I64(p); p += 8;
        p += 8;                                   // chain links
        if (v >= 53) p += 8;
        long settingsOff = I64(p); p += 8;
        p += 8;                                   // wind settings
        int groupCount = d[p], settingsCount = d[p + 1], collisionCount = d[p + 2];
        p += 8;
        p += 8;                                   // attr flags, parameter flag
        f.CalculateStepTime = F(p);

        for (int i = 0; i < settingsCount; i++)
        {
            long s = settingsOff + (long)i * settingSize;
            long q = s + 8 + 16;                  // skip collider filter path + spray parameters
            uint id = U32(q); q += 4 + 4;
            var gravity = V3(q); q += 12 + 12;    // gravity, muzzle velocity
            float damping = F(q), second = F(q + 4); q += 12 + 20;   // damping, second damping, speed, min/pow..., collide max vel
            float spring = F(q), springLimit = F(q + 4); q += 4 + 8 + 4;
            float motionForce = 0;
            if (v >= 52) { motionForce = F(q); q += 8; }
            float reduceSelf = F(q); q += 12;
            float friction = F(q); q += 4 + 4 + 4;   // friction, shock absorption, elasticity
            float coefExt = F(q); q += 4 + 4 + 4 + 4 + 4;   // external, stretch, angle limit interaction, shooting, group attr
            q += 4;                               // wind effect
            float velLimit = F(q), hardness = F(q + 4);
            f.Settings.Add(new ChainSetting(id, gravity, damping, second, spring, springLimit, motionForce, reduceSelf, friction, coefExt, velLimit, hardness));
        }

        for (int i = 0; i < collisionCount; i++)
        {
            long c = collisionOff + i * 80L;
            var pos = V3(c + 8); var pair = V3(c + 20); var rot = Q(c + 32);
            uint joint = U32(c + 52), pairJoint = U32(c + 56);
            float radius = F(c + 60), endRadius = F(c + 64);
            byte shape = d[c + 72];
            f.Collisions.Add(new ChainCollision(joint, pairJoint, pos, pair, rot, radius, endRadius, shape));
        }

        for (int i = 0; i < groupCount; i++)
        {
            long g = groupOff + (long)i * groupSize;
            string name = Str(I64(g));
            long nodeOff = I64(g + 8);
            int settingId = I32(g + 16);
            int nodeCount = d[g + 20];
            uint hash = U32(g + 24), attr = U32(g + 28);
            var nodes = new List<ChainNode>(nodeCount);
            for (int n = 0; n < nodeCount; n++)
            {
                long o = nodeOff + n * 80L;
                ChainJiggle? jiggle = null;
                long jo = I64(o + 64);
                if (jo > 0 && jo + 72 <= d.Length)
                    jiggle = new ChainJiggle(V3(jo), V3(jo + 16), U32(jo + 48), F(jo + 52), F(jo + 56), F(jo + 60));
                nodes.Add(new ChainNode(Q(o), F(o + 16), F(o + 20), F(o + 32), U32(o + 48), U32(o + 52), d[o + 60], d[o + 61], d[o + 62], d[o + 63], F(o + 72), jiggle));
            }
            f.Groups.Add(new ChainGroup(name, hash, settingId, attr, nodes));
        }
        return f;
    }
}
