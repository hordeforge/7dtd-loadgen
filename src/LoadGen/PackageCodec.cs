using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace SevenDTD.LoadGen;

/// <summary>
/// Wire helpers for 7DTD NetPackage framing (from Assembly-CSharp NetConnectionSimple /
/// NetworkServerLiteNetLib).
///
/// Challenge (pre-auth): raw 17 bytes [0xCA][Guid16].
///
/// Game messages (LiteNetLib, reservedHeaderBytes=1):
///   [channel:u8]
///   [payloadSize:i32][compressed:u8][encrypted:u8][pkgCount:u16]
///   payload of payloadSize bytes (uncompressed path used here):
///     repeated: [contentLen:i32][pkgId:u16][body...]
///     where contentLen = size of (pkgId+body), EXCLUDING the contentLen field itself
///     (see NetConnectionSimple.WriteToStream: length = end - start - 4).
///
/// All multi-byte integers on the wire are little-endian. BinaryPrimitives
/// reads/writes are explicitly LE; the BinaryReader/BinaryWriter paths emit
/// host order, which equals wire order only while every supported .NET 8
/// runtime is little-endian (big-endian targets were dropped in .NET 5).
/// WireEndiannessTests pins that assumption so a future host-order mismatch
/// fails loudly instead of silently corrupting frames.
/// </summary>
public static class PackageCodec
{
    public const int MaxPackageMappings = 4096;
    public const byte ChallengeChannelMarker = 202;
    public const int ChallengeSize = 17;
    /// <summary>LiteNetLib reserved header size (channel byte at Items[0]).</summary>
    public const int ReservedHeaderBytes = 1;
    /// <summary>Outer envelope after channel: size(4)+comp(1)+enc(1)+count(2).</summary>
    public const int OuterEnvelopeAfterChannel = 8;

    // NetPackageEntityAliveFlags constants (from live Assembly-CSharp literals)
    public const ushort FlagAimingGun = 4;
    public const ushort FlagSpawned = 8;
    public const ushort FlagJumping = 16;
    public const ushort FlagBreakingBlocks = 32;
    public const ushort FlagCrouching = 512;

    // EnumDamageSource / EnumDamageTypes from Assembly-CSharp
    public const byte DamageSourceExternal = 0;
    public const byte DamageSourceInternal = 1;
    public const byte DamageTypeSuffocation = 16; // drown
    public const byte DamageTypeSuicide = 26;
    public const byte DamageTypeBashing = 3; // "zombie-like" blunt

    /// <summary>Build the game's real NetPackageExplosionInitiate payload for thrown dynamite.</summary>
    public static byte[] BuildDynamiteExplosion(
        ushort packageId, int entityId, float x, float y, float z, float delaySeconds = 4f)
    {
        return FrameChannelPackage(0, packageId, w =>
        {
            // worldPos, blockPos, rotation
            w.Write(x); w.Write(y); w.Write(z);
            w.Write((int)MathF.Floor(x)); w.Write((int)MathF.Floor(y)); w.Write((int)MathF.Floor(z));
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);

            using var explosion = new MemoryStream();
            using (var e = new BinaryWriter(explosion, Encoding.UTF8, leaveOpen: true))
            {
                e.Write((short)22);       // dynamite particle index
                e.Write((short)0);        // duration * 10
                e.Write((short)100);      // block radius 5 * 20
                e.Write((short)6);        // entity radius
                e.Write((short)100);      // blast power
                e.Write(3000f);           // block damage
                e.Write(550f);            // entity damage
                e.Write(string.Empty);    // block tags
                e.Write(false);           // affect heat map
                e.Write((short)6);        // explosion damage type
                e.Write((short)0);        // damage multipliers
                e.Write((byte)0);         // buff actions
            }
            byte[] data = explosion.ToArray();
            w.Write((ushort)data.Length);
            w.Write(data);
            w.Write(entityId);
            w.Write(delaySeconds);
            w.Write(true);                // remove/damage blocks
            w.Write(false);               // no serialized ItemValue
        });
    }

    /// <summary>Fallback when PackageIds has not been received yet. Prefer server-advertised version.
    /// Stock V3.5.0 (b16): Constants..cctor IL builds VersionInformation(1, 3, 50, 16), which
    /// renders "V 3.5.0" and GSI "V.3.50.16". Older builds are rejected with VersionMismatch.</summary>
    public static readonly VersionInfo GameVersion = new(1, 3, 50, 16); // EGameReleaseType.V=1; V3.5.0 (b16)

    public readonly record struct VersionInfo(byte ReleaseType, int Major, int Minor, int Build);

    public static byte[] BuildChallengeReply(ReadOnlySpan<byte> challengePacket)
    {
        if (challengePacket.Length != ChallengeSize)
            throw new ArgumentException($"challenge must be {ChallengeSize} bytes, got {challengePacket.Length}");
        if (challengePacket[0] != ChallengeChannelMarker)
            throw new ArgumentException($"challenge marker want {ChallengeChannelMarker}, got {challengePacket[0]}");
        return challengePacket.ToArray();
    }

    public static bool TryParseChallenge(ReadOnlySpan<byte> data, out Guid challenge)
    {
        challenge = default;
        if (data.Length != ChallengeSize || data[0] != ChallengeChannelMarker)
            return false;
        challenge = new Guid(data.Slice(1, 16));
        return true;
    }

    // Scratch builder state, one per thread: the action loop builds one frame
    // per move/flags/chat/damage packet per bot, so steady-state allocations
    // must stay at exactly one (the returned array below). The scratch stream
    // keeps the high-water mark of the largest body built on this thread.
    [ThreadStatic] static MemoryStream? _scratchBody;
    [ThreadStatic] static BinaryWriter? _scratchBodyWriter;

    /// <summary>Offset of the first body byte inside a framed single-package
    /// message: channel(1) + size(4) + comp(1) + enc(1) + count(2) +
    /// contentLen(4) + pkgId(2).</summary>
    internal const int InnerBodyOffset = 15;

    /// <summary>Allocate the final frame array and write everything before the
    /// body. Callers fill the body at <see cref="InnerBodyOffset"/>; LiteNetLib
    /// retains ReliableOrdered payloads for retransmission, so this array is
    /// always freshly allocated and never pooled.</summary>
    static byte[] NewFrame(byte channel, ushort packageId, int bodyLen)
    {
        // Inner: contentLen excludes its own 4 bytes (WriteToStream: end - start - 4)
        int contentLen = 2 + bodyLen;      // pkgId + body
        int payloadSize = 4 + contentLen;  // contentLen field + content
        byte[] frame = new byte[ReservedHeaderBytes + OuterEnvelopeAfterChannel + payloadSize];
        frame[0] = channel;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payloadSize);
        // bytes 5,6 stay zero: not compressed, not encrypted
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7), 1); // package count
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(9), contentLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13), packageId);
        return frame;
    }

    /// <summary>
    /// Build one game package for LiteNetLib.Send matching live NetConnectionSimple + LiteNet.
    /// Always includes channel reserved byte + outer envelope (uncompressed, unencrypted).
    /// Must not be nested inside another <see cref="FrameChannelPackage"/> body callback:
    /// the scratch buffer is per-thread and single-slot (no builder nests today).
    /// </summary>
    public static byte[] FrameChannelPackage(byte channel, ushort packageId, Action<BinaryWriter> writeBody)
    {
        var bodyMs = _scratchBody ??= new MemoryStream(256);
        var bodyW = _scratchBodyWriter ??= new BinaryWriter(bodyMs, Encoding.UTF8, leaveOpen: true);
        bodyMs.SetLength(0);
        writeBody(bodyW);
        bodyW.Flush();

        byte[] frame = NewFrame(channel, packageId, (int)bodyMs.Length);
        bodyMs.Position = 0;
        bodyMs.ReadExactly(frame.AsSpan(frame.Length - (int)bodyMs.Length));
        return frame;
    }

    public static void WriteVersion(BinaryWriter w, VersionInfo v)
    {
        w.Write(v.ReleaseType);
        w.Write(v.Major);
        w.Write(v.Minor);
        w.Write(v.Build);
    }

    public static VersionInfo ReadVersion(BinaryReader r) =>
        new(r.ReadByte(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());

    /// <summary>PlatformUserIdentifier ToStream (null → 0; Local → 1,1,platform,id).</summary>
    public static void WritePlatformUser(BinaryWriter w, string? platform, string? userId)
    {
        if (string.IsNullOrEmpty(platform) || string.IsNullOrEmpty(userId))
        {
            w.Write((byte)0);
            return;
        }
        w.Write((byte)1);
        w.Write((byte)1); // include custom? game writes second 1 before strings when non-null
        w.Write(platform);
        w.Write(userId);
    }

    public static void WriteLocalUser(BinaryWriter w, string playerName)
        => WritePlatformUser(w, "Local", playerName);

    public static byte[] BuildPlayerLogin(
        ushort packageId,
        string playerName,
        string versionLong,
        string compVersionLong,
        ulong discordUserId = 0)
    {
        return FrameChannelPackage(0, packageId, w =>
        {
            w.Write(playerName);
            WriteLocalUser(w, playerName); // platformUserAndToken.Item1 + empty token string
            w.Write(""); // platform token
            WriteLocalUser(w, playerName); // crossplatform
            w.Write("");
            w.Write(versionLong);
            w.Write(compVersionLong);
            w.Write(discordUserId);
        });
    }

    public static byte[] BuildEntityPosAndRot(
        ushort packageId,
        int entityId,
        float x, float y, float z,
        float rotX, float rotY, float rotZ,
        bool onGround,
        byte channel = 0,
        bool useQRotation = false,
        float qX = 0f, float qY = 0f, float qZ = 0f, float qW = 1f)
    {
        // Abs keyframe path (every AbsKeyframeInterval-th move): direct write
        // like the rel-position hot path in BuildEntityRelPosAndRot below;
        // quaternion variant split out for the same display-class reason.
        if (!useQRotation)
        {
            const int bodyLen = GoldenBodySize.EntityPosAndRotNoQ; // 30
            byte[] frame = NewFrame(channel, packageId, bodyLen);
            int o = InnerBodyOffset;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(o), entityId);
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 4), x);
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 8), y);
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 12), z);
            frame[o + 16] = 0; // bUseQRotation = false
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 17), rotX);
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 21), rotY);
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(o + 25), rotZ);
            frame[o + 29] = onGround ? (byte)1 : (byte)0;
            return frame;
        }
        return BuildEntityPosAndRotQ(packageId, entityId, x, y, z, qX, qY, qZ, qW, onGround, channel);
    }

    /// <summary>Cold quaternion variant kept out of the hot builder above.</summary>
    private static byte[] BuildEntityPosAndRotQ(
        ushort packageId, int entityId,
        float x, float y, float z,
        float qX, float qY, float qZ, float qW,
        bool onGround, byte channel)
    {
        return FrameChannelPackage(channel, packageId, w =>
        {
            w.Write(entityId);
            w.Write(x);
            w.Write(y);
            w.Write(z);
            w.Write(true);
            w.Write(qX);
            w.Write(qY);
            w.Write(qZ);
            w.Write(qW);
            w.Write(onGround);
        });
    }

    /// <summary>
    /// EntityRelPosAndRot : EntityRotation : EntityTargeted (live Assembly-CSharp write IL).
    /// EntityRotation.write when !bUseQ: entityId + bool + 3×Int16 rot, then RET (no qrot).
    /// RelPos then: dPos 3×Int16, onGround, updateSteps Int16.
    /// Body (!bUseQ) = 4+1+6+6+1+2 = 20. contentLen with pkgId = 22.
    /// Live server GetLength() = 20; mismatch 22-vs-38 was always-writing qrot.
    /// Rot Int16s are packed degrees: deg/360*256 (ProcessPackage multiplies back).
    /// </summary>
    public static byte[] BuildEntityRelPosAndRot(
        ushort packageId,
        int entityId,
        short dx, short dy, short dz,
        short rotX, short rotY, short rotZ,
        bool onGround,
        short updateSteps,
        bool useQRotation = false,
        float qX = 0f, float qY = 0f, float qZ = 0f, float qW = 1f,
        byte channel = 0)
    {
        // Hottest builder in the tool (one frame per move tick per bot): write
        // the fixed !useQ body straight into the final array - exactly one
        // allocation per frame. The rare quaternion variant lives in its own
        // method: a cold lambda capturing these parameters would force a
        // display-class allocation on every entry of the hot path.
        if (!useQRotation)
        {
            const int bodyLen = GoldenBodySize.EntityRelPosAndRotNoQ; // 20
            byte[] frame = NewFrame(channel, packageId, bodyLen);
            int o = InnerBodyOffset;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(o), entityId);
            frame[o + 4] = 0; // bUseQRotation = false
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 5), rotX);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 7), rotY);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 9), rotZ);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 11), dx);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 13), dy);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 15), dz);
            frame[o + 17] = onGround ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(o + 18), updateSteps);
            return frame;
        }
        return BuildEntityRelPosAndRotQ(packageId, entityId, dx, dy, dz, rotX, rotY, rotZ,
            onGround, updateSteps, qX, qY, qZ, qW, channel);
    }

    /// <summary>Cold quaternion variant kept out of the hot builder above.</summary>
    private static byte[] BuildEntityRelPosAndRotQ(
        ushort packageId, int entityId,
        short dx, short dy, short dz,
        short rotX, short rotY, short rotZ,
        bool onGround, short updateSteps,
        float qX, float qY, float qZ, float qW,
        byte channel)
    {
        return FrameChannelPackage(channel, packageId, w =>
            WriteEntityRelPosAndRotBody(w, entityId, dx, dy, dz, rotX, rotY, rotZ,
                onGround, updateSteps, useQRotation: true, qX, qY, qZ, qW));
    }

    public static void WriteEntityRelPosAndRotBody(
        BinaryWriter w,
        int entityId,
        short dx, short dy, short dz,
        short rotX, short rotY, short rotZ,
        bool onGround,
        short updateSteps,
        bool useQRotation = false,
        float qX = 0f, float qY = 0f, float qZ = 0f, float qW = 1f)
    {
        // NetPackageEntityTargeted + EntityRotation.write (branch, not both rot and qrot)
        w.Write(entityId);
        w.Write(useQRotation);
        if (!useQRotation)
        {
            w.Write(rotX);
            w.Write(rotY);
            w.Write(rotZ);
        }
        else
        {
            w.Write(qX);
            w.Write(qY);
            w.Write(qZ);
            w.Write(qW);
        }
        // NetPackageEntityRelPosAndRot tail
        w.Write(dx);
        w.Write(dy);
        w.Write(dz);
        w.Write(onGround);
        w.Write(updateSteps);
    }

    /// <summary>Pack degrees into game RelPos rot Int16 (0..256 maps to 0..360°).</summary>
    public static short PackAngle256(float degrees)
    {
        float n = degrees % 360f;
        if (n < 0f) n += 360f;
        return (short)Math.Clamp((int)Math.Round(n / 360f * 256f), 0, 255);
    }

    /// <summary>Body-only sizes from live Assembly-CSharp write IL (excludes frame len/id).
    /// Unchanged in V3.5.0 b16: the package registry and every body built or
    /// size-pinned here are identical to V3.4.0 b10. The one changed body,
    /// NetPackageAddRemoveBuff, gains a trailing instigatorItemName string and is
    /// decoded by NetworkStateObserver, not by these builders.</summary>
    public static class GoldenBodySize
    {
        // entityId(4)+pos3f(12)+bUseQ(1)+rot3f(12)+onGround(1) = 30 when !bUseQ
        public const int EntityPosAndRotNoQ = 30;
        // entityId(4)+pos3f(12)+bUseQ(1)+qrot4f(16)+onGround(1) = 34 when bUseQ
        public const int EntityPosAndRotQ = 34;
        // entityId(4)+bUseQ(1)+rot3i16(6)+dPos3i16(6)+onGround(1)+steps i16(2) = 20 when !bUseQ
        // (qrot only when bUseQ=true; never both). contentLen with pkgId = 22.
        public const int EntityRelPosAndRotNoQ = 20;
        // entityId(4)+flags u16(2) = 6
        public const int EntityAliveFlags = 6;
        /// <summary>contentLen on wire = pkgId(2)+body (must match server parse).</summary>
        public const int EntityRelPosAndRotNoQContentLen = 22;
    }

    /// <summary>Stock V3.5.0 (b16) wire package ids and registry size.
    /// <para>
    /// The V3.4.0 b10 table below was measured from a live join on 2026-11-05
    /// (7dtd-engine-research/.scratch/livejoin-v340/join-v340.pcap): a stock
    /// V3.4.0 b10 client sent these ids over LiteNet. V3.5.0 b16 keeps the same
    /// 190 packages, registration walk and metadata order; the IL probe over the
    /// shipped DLL reproduces the table byte for byte and a 2026-12-21 live join
    /// advertised maps=190. NetPackageAddRemoveBuff (3) gained a trailing
    /// instigatorItemName string; no id moved and no package was added or removed.
    /// </para>
    /// <para>
    /// The client resolves ids from the server's PackageIds table by name and never
    /// routes by these values, so a mod assembly that adds a NetPackage subclass
    /// shifts the wire ids without a client change.
    /// </para></summary>
    public static class StockWireIds
    {
        /// <summary>Registered wire packages advertised in PackageIds (ids 0..189).</summary>
        public const int PackageCount = 190;

        public const ushort PackageIds = 0;
        public const ushort AuthConfirmation = 20;
        public const ushort Chat = 28;
        public const ushort DamageEntity = 39;
        public const ushort EntityAliveFlags = 60;
        public const ushort EntityLookAt = 64;
        public const ushort EntityPosAndRot = 67;
        public const ushort EntityRelPosAndRot = 70;
        public const ushort ExplosionInitiate = 83;
        public const ushort ItemActionEffects = 92;
        public const ushort LockTarget = 98;
        public const ushort PlayerEquipment = 114;
        public const ushort PlayerId = 115;
        public const ushort PlayerInventory = 116;
        public const ushort PlayerLogin = 119;
        public const ushort PlayerLoginAnswer = 120;
        public const ushort PlayerSpawnedInWorld = 123;
        public const ushort RequestToEnterGame = 136;
        public const ushort RequestToSpawnPlayer = 138;
        public const ushort SignDataRequest = 147;
        public const ushort SignDataResponse = 148;
        public const ushort SingleSignData = 149;
        public const ushort SignDelete = 150;
        public const ushort SimpleChat = 151;
    }

    /// <summary>Extract first package body from a live-framed LiteNet game message.</summary>
    public static byte[] ExtractBody(byte[] framed)
    {
        var pkgs = ParseChannelPayload(framed);
        if (pkgs.Count == 0)
            throw new ArgumentException($"no packages in frame len={framed.Length}");
        return pkgs[0].body;
    }

    /// <summary>
    /// Assert package body layouts match game IL. Returns null on success, else error.
    /// Invoked by --golden-wire CLI (not mock-server circular).
    /// </summary>
    public static string? AssertGoldenWireLayouts()
    {
        // PosAndRot
        var posFrame = BuildEntityPosAndRot(99, 42, 1.5f, 2.5f, 3.5f, 10f, 20f, 30f, true);
        var posBody = ExtractBody(posFrame);
        if (posBody.Length != GoldenBodySize.EntityPosAndRotNoQ)
            return $"PosAndRot body len={posBody.Length} want {GoldenBodySize.EntityPosAndRotNoQ}";
        if (BinaryPrimitives.ReadInt32LittleEndian(posBody.AsSpan(0)) != 42)
            return "PosAndRot entityId mismatch";
        if (Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(posBody.AsSpan(4)) - 1.5f) > 1e-5)
            return "PosAndRot pos.x mismatch";
        if (posBody[16] != 0) // bUseQRotation false
            return "PosAndRot bUseQRotation want false";
        // rot floats at offset 17
        if (Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(posBody.AsSpan(17)) - 10f) > 1e-5)
            return "PosAndRot rot.x mismatch (want Single)";

        // PosAndRot bUseQ path: qrot 4xf32 replaces rot 3xf32 (body 34, no rot tail)
        var posQ = BuildEntityPosAndRot(
            99, 42, 1.5f, 2.5f, 3.5f, 0f, 0f, 0f, true, useQRotation: true,
            qX: 0f, qY: 0f, qZ: 0f, qW: 1f);
        var posQBody = ExtractBody(posQ);
        if (posQBody.Length != GoldenBodySize.EntityPosAndRotQ)
            return $"PosAndRot bUseQ body len={posQBody.Length} want {GoldenBodySize.EntityPosAndRotQ}";
        if (posQBody[16] != 1)
            return "PosAndRot bUseQ bUseQRotation want true";
        if (Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(posQBody.AsSpan(29)) - 1f) > 1e-5)
            return "PosAndRot qrot.w mismatch (want 1f at 29)";
        if (posQBody[33] != 1)
            return "PosAndRot qrot tail onGround mismatch (want 1 at 33)";

        // RelPosAndRot (!bUseQ): rot Int16 only (NO qrot). Live server contentLen=22.
        var relFrame = BuildEntityRelPosAndRot(
            99, 7, dx: 10, dy: 0, dz: -5,
            rotX: 100, rotY: 200, rotZ: 50,
            onGround: true, updateSteps: 2);
        var relBody = ExtractBody(relFrame);
        if (relBody.Length != GoldenBodySize.EntityRelPosAndRotNoQ)
            return $"RelPos body len={relBody.Length} want {GoldenBodySize.EntityRelPosAndRotNoQ} (no qrot when !bUseQ)";
        // contentLen at offset 9 of full frame = 2+body
        int relContentLen = BinaryPrimitives.ReadInt32LittleEndian(relFrame.AsSpan(9));
        if (relContentLen != GoldenBodySize.EntityRelPosAndRotNoQContentLen)
            return $"RelPos contentLen={relContentLen} want {GoldenBodySize.EntityRelPosAndRotNoQContentLen} (live server parse size)";
        if (BinaryPrimitives.ReadInt32LittleEndian(relBody.AsSpan(0)) != 7)
            return "RelPos entityId mismatch";
        if (relBody[4] != 0)
            return "RelPos bUseQRotation want false";
        // offsets 5,7,9 = Int16 rot (not Single, no qrot after)
        if (BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(5)) != 100)
            return "RelPos rot.x want Int16 100";
        if (BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(7)) != 200)
            return "RelPos rot.y want Int16 200";
        if (BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(9)) != 50)
            return "RelPos rot.z want Int16 50";
        // dPos immediately after rot (offset 11), NOT after 16-byte qrot
        if (BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(11)) != 10
            || BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(13)) != 0
            || BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(15)) != -5)
            return "RelPos dPos Int16 mismatch (must follow rot, no qrot)";
        if (relBody[17] != 1)
            return "RelPos onGround want true";
        if (BinaryPrimitives.ReadInt16LittleEndian(relBody.AsSpan(18)) != 2)
            return "RelPos updateSteps want 2";
        // bUseQ path: body is larger (entityId+bool+4f + dPos+onground+steps = 4+1+16+6+1+2 = 30)
        var relQ = BuildEntityRelPosAndRot(
            99, 8, dx: 1, dy: 0, dz: 0, rotX: 0, rotY: 0, rotZ: 0,
            onGround: true, updateSteps: 1, useQRotation: true, qW: 1f);
        var relQBody = ExtractBody(relQ);
        if (relQBody.Length != 30)
            return $"RelPos bUseQ body len={relQBody.Length} want 30";

        // AliveFlags
        var flagsFrame = BuildEntityAliveFlags(99, 9, FlagJumping | FlagSpawned);
        var flagsBody = ExtractBody(flagsFrame);
        if (flagsBody.Length != GoldenBodySize.EntityAliveFlags)
            return $"AliveFlags body len={flagsBody.Length} want {GoldenBodySize.EntityAliveFlags}";
        if (BinaryPrimitives.ReadInt32LittleEndian(flagsBody.AsSpan(0)) != 9)
            return "AliveFlags entityId mismatch";
        if (BinaryPrimitives.ReadUInt16LittleEndian(flagsBody.AsSpan(4)) != (FlagJumping | FlagSpawned))
            return "AliveFlags flags mismatch";

        // Outer envelope: channel + size + flags + count + one inner package
        if (posFrame.Length < ReservedHeaderBytes + OuterEnvelopeAfterChannel + 6)
            return "frame missing outer envelope";
        if (posFrame[0] != 0)
            return "channel want 0";
        if (posFrame[5] != 0 || posFrame[6] != 0)
            return "compressed/encrypted want 0";
        if (BinaryPrimitives.ReadUInt16LittleEndian(posFrame.AsSpan(7)) != 1)
            return "pkgCount want 1";
        int payloadSize = BinaryPrimitives.ReadInt32LittleEndian(posFrame.AsSpan(1));
        if (1 + 8 + payloadSize != posFrame.Length)
            return $"payloadSize={payloadSize} + header != framed={posFrame.Length}";
        // contentLen excludes its own 4 bytes
        int contentLen = BinaryPrimitives.ReadInt32LittleEndian(posFrame.AsSpan(9));
        if (contentLen != 2 + GoldenBodySize.EntityPosAndRotNoQ)
            return $"contentLen={contentLen} want {2 + GoldenBodySize.EntityPosAndRotNoQ}";

        // PlayerLogin body: 8 fields (name, platform user+token, crossplatform
        // user+token, version, compVersion, discordId). Parse the body back and
        // verify the sequence (string fields: 4-byte length + UTF8; u64 at tail).
        // The login sends the display form (VersionLongString), which is what
        // VersionAuthorizer compares: b16 (1,3,50,16) renders "V 3.5.0".
        string ver = VersionLongString(GameVersion);
        if (ver != "V 3.5.0")
            return $"VersionLongString want 'V 3.5.0' got '{ver}' (Minor packed)";
        var login = BuildPlayerLogin(1, "golden", ver, ver, discordUserId: 0xDEADBEEF);
        var loginBody = ExtractBody(login);
        int off = 0;
        string ReadStr()
        {
            // BinaryReader.ReadString uses 7-bit length encoding (server-side
            // NetPackagePlayerLogin::read calls ReadString, IL=37).
            int len = 0, shift = 0, b;
            do
            {
                if (off >= loginBody.Length)
                    throw new InvalidDataException($"login 7-bit len overflows at {off}");
                b = loginBody[off++];
                len |= (b & 0x7f) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            if (off + len > loginBody.Length)
                throw new InvalidDataException($"login string len={len} at {off} overflows body {loginBody.Length}");
            string s = System.Text.Encoding.UTF8.GetString(loginBody, off, len);
            off += len;
            return s;
        }
        if (ReadStr() != "golden") return "Login name mismatch";
        // PlatformUserIdentifierAbs.FromStream(BinaryReader) reads: ReadBoolean()
        // (presence), ReadByte() (type, discarded), then platform + userId strings.
        void ReadUserPair(string wantPlatform)
        {
            if (loginBody[off++] != 1) throw new InvalidDataException("user presence flag want 1");
            if (loginBody[off++] != 1) throw new InvalidDataException("user type byte want 1");
            if (ReadStr() != wantPlatform) throw new InvalidDataException($"platform want {wantPlatform}");
            if (ReadStr() != "golden") throw new InvalidDataException("userId want golden");
        }
        ReadUserPair("Local");   // platformUserAndToken
        if (ReadStr() != "") return "Login platform token want empty";
        ReadUserPair("Local");   // crossplatformUserAndToken
        if (ReadStr() != "") return "Login crossplatform token want empty";
        if (ReadStr() != ver) return "Login version mismatch";
        if (ReadStr() != ver) return "Login compVersion mismatch";
        if (off + 8 != loginBody.Length) return $"Login tail want 8-byte u64 at {off}, body {loginBody.Length}";
        if (BinaryPrimitives.ReadUInt64LittleEndian(loginBody.AsSpan(off)) != 0xDEADBEEF) return "Login discordUserId mismatch";

        // RequestToSpawnPlayer: chunkViewDim:i16, PlayerProfile.Write (v5),
        // nearEntityId:i32. Parse back and verify sequence.
        var rts = BuildRequestToSpawnPlayer(1, chunkViewDim: 8, nearEntityId: 77, isMale: false);
        var rtsBody = ExtractBody(rts);
        int ro = 0;
        if (rtsBody.Length < 2) return "RTS body too short";
        if (BinaryPrimitives.ReadInt16LittleEndian(rtsBody.AsSpan(ro)) != 8) return "RTS chunkViewDim want 8";
        ro += 2;
        if (BinaryPrimitives.ReadInt32LittleEndian(rtsBody.AsSpan(ro)) != 5) return "RTS profile version want 5";
        ro += 4;
        string rtsStr()
        {
            int len = 0, shift = 0, b;
            do { b = rtsBody[ro++]; len |= (b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
            if (ro + len > rtsBody.Length) throw new InvalidDataException("RTS str overflow");
            var s = System.Text.Encoding.UTF8.GetString(rtsBody, ro, len);
            ro += len;
            return s;
        }
        if (rtsStr() != "BaseMale") return "RTS archetype want BaseMale";
        if (rtsBody[ro++] != 0) return "RTS isMale want false";
        if (rtsStr() != "White") return "RTS raceName want White";
        if (rtsBody[ro++] != 0) return "RTS variantNumber want 0";
        foreach (var want in new[] { "", "", "", "", "", "Blue01" }) // hair, hairColor, mustache, chops, beard, eyeColor
            if (rtsStr() != want) return $"RTS profile field want '{want}'";
        if (ro + 4 != rtsBody.Length) return $"RTS tail want nearEntityId i32 at {ro}, body {rtsBody.Length}";
        if (BinaryPrimitives.ReadInt32LittleEndian(rtsBody.AsSpan(ro)) != 77) return "RTS nearEntityId want 77";

        // PlayerSpawnedInWorld: respawnReason:i32, position:Vector3i (3xi32 via
        // StreamUtils.Write), entityId:i32 (write IL=16). Parse back.
        var spawn = BuildPlayerSpawnedInWorld(1, respawnReason: 3, posX: 10, posY: 20, posZ: 30, entityId: 99);
        var spawnBody = ExtractBody(spawn);
        if (spawnBody.Length != 4 + 12 + 4) return $"SpawnedInWorld body len={spawnBody.Length} want 20";
        if (BinaryPrimitives.ReadInt32LittleEndian(spawnBody.AsSpan(0)) != 3) return "SpawnedInWorld respawnReason want 3";
        if (BinaryPrimitives.ReadInt32LittleEndian(spawnBody.AsSpan(4)) != 10 || BinaryPrimitives.ReadInt32LittleEndian(spawnBody.AsSpan(8)) != 20
            || BinaryPrimitives.ReadInt32LittleEndian(spawnBody.AsSpan(12)) != 30)
            return "SpawnedInWorld position mismatch";
        if (BinaryPrimitives.ReadInt32LittleEndian(spawnBody.AsSpan(16)) != 99) return "SpawnedInWorld entityId want 99";

        // Live PackageIds head fixtures (channel0, uncompressed, pkgId 0),
        // captured from dedicated RECV (first 48 bytes). V3.0.1 (b4) and V3.1.0
        // (b14) carried 189 mappings; V3.5.0 (b16) carries 190, the same registry
        // V3.4.0 measured. Envelope fields are identical across them; the version
        // triple, payload/content sizes and mapping count move together.
        static string? CheckLivePackageIdsHead(
            byte[] liveHead, int minor, int build, int payloadSize, int contentLen, int maps, string label)
        {
            if (liveHead[0] != 0) return label + " hex channel";
            int livePayload = BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(1));
            if (livePayload != payloadSize) return label + $" payloadSize want {payloadSize} got {livePayload}";
            if (liveHead[5] != 0 || liveHead[6] != 0) return label + " comp/enc";
            if (BinaryPrimitives.ReadUInt16LittleEndian(liveHead.AsSpan(7)) != 1) return label + " count";
            int liveContent = BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(9));
            if (liveContent != contentLen) return label + $" contentLen want {contentLen} got {liveContent}";
            if (BinaryPrimitives.ReadUInt16LittleEndian(liveHead.AsSpan(13)) != 0) return label + " pkgId want 0";
            // version @15: release:u8 major:i32 minor:i32 build:i32
            if (liveHead[15] != 1
                || BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(16)) != 3
                || BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(20)) != minor
                || BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(24)) != build)
                return label + " version fields";
            if (BinaryPrimitives.ReadInt32LittleEndian(liveHead.AsSpan(28)) != maps)
                return label + $" map count want {maps}";
            return null;
        }

        // Historical V3.0.1 (b4): minor=1 build=4, maps=189
        byte[] liveHead301 = Convert.FromHexString(
            "00BC12000000000100B8120000000001030000000100000004000000BD000000144E65745061636B6167655061636B61");
        // Live V3.1.0 (b14): minor=10 build=14, maps=189 (captured 2026-08-02 Navezgane join)
        byte[] liveHead310 = Convert.FromHexString(
            "00BC12000000000100B8120000000001030000000A0000000E000000BD000000144E65745061636B6167655061636B61");
        // Live V3.5.0 (b16): minor=50 build=16, maps=190 (captured 2026-12-21 join)
        byte[] liveHead350 = Convert.FromHexString(
            "00C912000000000100C5120000000001030000003200000010000000BE000000144E65745061636B6167655061636B61");
        var err301 = CheckLivePackageIdsHead(liveHead301, minor: 1, build: 4, payloadSize: 0x12BC, contentLen: 0x12B8, maps: 189, label: "v3.0.1 fixture");
        if (err301 != null) return err301;
        var err310 = CheckLivePackageIdsHead(liveHead310, minor: 10, build: 14, payloadSize: 0x12BC, contentLen: 0x12B8, maps: 189, label: "v3.1.0 fixture");
        if (err310 != null) return err310;
        var err350 = CheckLivePackageIdsHead(liveHead350, minor: 50, build: 16, payloadSize: 0x12C9, contentLen: 0x12C5, maps: 190, label: "v3.5.0 fixture");
        if (err350 != null) return err350;

        // Stock id table <-> golden bodies: a frame built under the table id
        // must parse back under that id with the pinned body length, so a table
        // edit and a body-size edit cannot drift apart silently.
        static string? CheckTableBody(byte[] frame, ushort wantId, int wantBody, string label)
        {
            var pkgs = ParseChannelPayload(frame);
            if (pkgs.Count != 1) return label + " table frame package count";
            if (pkgs[0].id != wantId) return $"{label} table id={pkgs[0].id} want {wantId}";
            if (pkgs[0].body.Length != wantBody)
                return $"{label} table body={pkgs[0].body.Length} want {wantBody}";
            return null;
        }
        var tableBodyErr = CheckTableBody(
            BuildEntityPosAndRot(StockWireIds.EntityPosAndRot, 1, 0f, 0f, 0f, 0f, 0f, 0f, true),
            StockWireIds.EntityPosAndRot, GoldenBodySize.EntityPosAndRotNoQ, "PosAndRot");
        if (tableBodyErr != null) return tableBodyErr;
        tableBodyErr = CheckTableBody(
            BuildEntityRelPosAndRot(StockWireIds.EntityRelPosAndRot, 1, 0, 0, 0, 0, 0, 0, true, 0),
            StockWireIds.EntityRelPosAndRot, GoldenBodySize.EntityRelPosAndRotNoQ, "RelPos");
        if (tableBodyErr != null) return tableBodyErr;
        tableBodyErr = CheckTableBody(
            BuildEntityAliveFlags(StockWireIds.EntityAliveFlags, 1, FlagSpawned),
            StockWireIds.EntityAliveFlags, GoldenBodySize.EntityAliveFlags, "AliveFlags");
        if (tableBodyErr != null) return tableBodyErr;

        // Published ids must sit inside the advertised registry and be unique.
        // The const fields under StockWireIds are the table: reflection keeps a
        // single source instead of a parallel list that could disagree.
        var seenStockIds = new HashSet<ushort>();
        foreach (var field in typeof(StockWireIds).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (!field.IsLiteral || field.FieldType != typeof(ushort)) continue;
            if (field.GetRawConstantValue() is not ushort id)
                return field.Name + " stock id is not a ushort constant";
            if (id >= StockWireIds.PackageCount)
                return $"{field.Name} stock id {id} >= registry size {StockWireIds.PackageCount}";
            if (!seenStockIds.Add(id))
                return $"{field.Name} stock id {id} is duplicated in StockWireIds";
        }

        return null;
    }

    public static byte[] BuildEntityAliveFlags(
        ushort packageId,
        int entityId,
        ushort flags,
        byte channel = 0)
    {
        // Jump/crouch/aim/break flags fire constantly in combat modes: direct
        // write, same rationale as the position builders.
        const int bodyLen = GoldenBodySize.EntityAliveFlags; // 6
        byte[] frame = NewFrame(channel, packageId, bodyLen);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(InnerBodyOffset), entityId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(InnerBodyOffset + 4), flags);
        return frame;
    }

    /// <summary>NetPackageSimpleChat: msg:string + recipientCount:i32 (+ ids). count=0 = broadcast.</summary>
    public static byte[] BuildSimpleChat(ushort packageId, string message, byte channel = 0)
    {
        return FrameChannelPackage(channel, packageId, w =>
        {
            w.Write(message ?? "");
            w.Write(0); // no recipient filter → all
        });
    }

    /// <summary>
    /// NetPackageDamageEntity write order from Assembly-CSharp IL (V3.2.0:
    /// packed u32 flags + KillXPScale, changelog-3.2.0 §3.1 / protocol.md
    /// §6.5). Used for suicide (Internal+Suicide+fatal), drown
    /// (Internal+Suffocation), and external "killed" hits
    /// (External+Bashing+fatal).
    /// </summary>
    public static byte[] BuildDamageEntity(
        ushort packageId,
        int entityId,
        byte damageSource,
        byte damageType,
        ushort strength,
        bool fatal,
        int attackerEntityId = -1)
    {
        const uint fPainHit = 0x100;
        const uint fFatal = 0x010;
        uint flags = fPainHit | (fatal ? fFatal : 0u);
        return FrameChannelPackage(0, packageId, w =>
        {
            w.Write(entityId);
            w.Write(flags);
            w.Write(damageSource);
            w.Write(damageType);
            w.Write(strength);
            w.Write((byte)0); // hitDirection
            w.Write((short)0); // hitBodyPart
            w.Write((byte)0); // movementState
            w.Write(attackerEntityId);
            w.Write(0f); w.Write(-1f); w.Write(0f); // dirV
            w.Write(0); w.Write(0); w.Write(0); // blockPos Vector3i as 3×Int32
            w.Write(""); // hitTransformName
            w.Write(0f); w.Write(0f); w.Write(0f); // hitTransformPosition
            w.Write(0f); w.Write(0f); // uvHit
            w.Write(1f); // KillXPScale (V3.2.0)
            w.Write(1f); // damageMultiplier
            w.Write(0f); // random
            w.Write((byte)0); // bonusDamageType
            w.Write((byte)0); // StunType
            w.Write(0f); // StunDuration
            w.Write((byte)0); // ArmorSlot
            w.Write((byte)0); // ArmorSlotGroup
            w.Write((ushort)0); // ArmorDamage as UInt16
            w.Write(false); // attackingItem null
        });
    }

    public static byte[] BuildSuicide(ushort packageId, int entityId) =>
        BuildDamageEntity(packageId, entityId, DamageSourceInternal, DamageTypeSuicide, strength: 9999, fatal: true, attackerEntityId: entityId);

    public static byte[] BuildDrown(ushort packageId, int entityId) =>
        BuildDamageEntity(packageId, entityId, DamageSourceInternal, DamageTypeSuffocation, strength: 50, fatal: false, attackerEntityId: -1);

    public static byte[] BuildExternalKill(ushort packageId, int entityId, int attackerId = -2) =>
        BuildDamageEntity(packageId, entityId, DamageSourceExternal, DamageTypeBashing, strength: 9999, fatal: true, attackerEntityId: attackerId);

    public static byte[] BuildPackageIdsServer(
        ushort packageId,
        IReadOnlyList<string> typeNames,
        VersionInfo version,
        bool serverUseEac = false)
    {
        return FrameChannelPackage(0, packageId, w =>
        {
            WriteVersion(w, version);
            w.Write(typeNames.Count);
            foreach (var n in typeNames)
                w.Write(n);
            w.Write(serverUseEac);
            w.Write(false); // hasHostUserAndToken
        });
    }

    public static byte[] BuildPlayerLoginAnswer(
        ushort packageId,
        bool allowed,
        string data = "")
    {
        // Server-side write IL (NetPackagePlayerLoginAnswer::write, IL=46):
        // bAllowed:bool, data:string, platformLobbyId (PlatformLobbyId.Write =
        // u8 platform + string lobbyId, IL=12), platformUserAndToken.Item1
        // (ToStream = u8 flag + platform/name strings), Item2 token:string,
        // crossplatformUserAndToken.Item1, Item2 token:string. All always
        // present; the client gates on bAllowed in ProcessPackage, not here.
        return FrameChannelPackage(0, packageId, w =>
        {
            w.Write(allowed);
            w.Write(data ?? "");
            w.Write((byte)0); // PlatformLobbyId.Write: platform u8 (none)
            w.Write("");      // PlatformLobbyId.Write: lobbyId string
            WritePlatformUser(w, null, null); // ToStream: writes u8 0 (null user)
            w.Write("");      // token
            WritePlatformUser(w, null, null); // crossplatform
            w.Write("");      // token
        });
    }

    /// <summary>NetPackageAuthConfirmation has empty body (only package id from NetPackage.write).</summary>
    public static byte[] BuildAuthConfirmation(ushort packageId) =>
        FrameChannelPackage(0, packageId, _ => { });

    /// <summary>NetPackageRequestToEnterGame: empty body.</summary>
    public static byte[] BuildRequestToEnterGame(ushort packageId) =>
        FrameChannelPackage(0, packageId, _ => { });

    /// <summary>
    /// NetPackageRequestToSpawnPlayer: chunkViewDim:i16, PlayerProfile, nearEntityId:i32.
    /// PlayerProfile v5 write: version:i32, archetype, isMale, race, variant:u8, hair, hairColor,
    /// mustache, chops, beard, eyeColor.
    /// </summary>
    public static byte[] BuildRequestToSpawnPlayer(
        ushort packageId,
        int chunkViewDim = 8,
        int nearEntityId = -1,
        bool isMale = true)
    {
        return FrameChannelPackage(0, packageId, w =>
        {
            w.Write((short)chunkViewDim);
            // PlayerProfile.Write v5
            w.Write(5); // version
            w.Write("BaseMale"); // archetype
            w.Write(isMale);
            w.Write("White");
            w.Write((byte)0); // variant
            w.Write(""); // hair
            w.Write(""); // hairColor
            w.Write(""); // mustache
            w.Write(""); // chops
            w.Write(""); // beard
            w.Write("Blue01"); // eyeColor
            w.Write(nearEntityId);
        });
    }

    public static byte[] BuildPlayerSpawnedInWorld(
        ushort packageId,
        int respawnReason,
        int posX, int posY, int posZ,
        int entityId)
    {
        return FrameChannelPackage(0, packageId, w =>
        {
            w.Write(respawnReason);
            w.Write(posX);
            w.Write(posY);
            w.Write(posZ);
            w.Write(entityId);
        });
    }

    // Reused result list, one per thread: every received datagram parses into
    // one of these on the receive hot path. Contract: the returned list is
    // valid until the next ParseChannelPayload call on the same thread (body
    // arrays are always independent copies). Every caller drains it before the
    // next parse; none retains the list itself.
    [ThreadStatic] static List<(ushort id, byte[] body)>? _parsedPackages;

    /// <summary>
    /// Parse a LiteNet game message: channel + outer envelope + inner packages.
    /// Decompresses Noemax/raw DEFLATE payloads (DeflateStream). Encrypted not supported.
    /// The returned list is reused per thread: drain it before the next parse.
    /// </summary>
    public static List<(ushort id, byte[] body)> ParseChannelPayload(ReadOnlySpan<byte> data)
    {
        var list = _parsedPackages ??= new List<(ushort, byte[])>();
        list.Clear();
        // Need: channel(1) + size(4) + comp(1) + enc(1) + count(2) = 9
        if (data.Length < ReservedHeaderBytes + OuterEnvelopeAfterChannel)
            return list;

        int o = 0;
        o += ReservedHeaderBytes; // skip channel
        int payloadSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(o, 4));
        o += 4;
        byte compressed = data[o++];
        byte encrypted = data[o++];
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(o, 2));
        o += 2;

        // Compare via subtraction (o <= data.Length is guaranteed above) so a
        // crafted payloadSize near int.MaxValue cannot overflow o+payloadSize
        // into a negative that slips past the bound check and makes the Slice
        // below throw.
        if (payloadSize < 0 || payloadSize > data.Length - o)
            return list;
        if (encrypted != 0)
            return list; // EAC encryption not implemented

        // Uncompressed frames parse straight from the receive buffer: copying
        // the whole payload first was a full extra allocation per packet on the
        // hottest receive path. Only compressed frames need the byte[] (for
        // inflation); bodies are always copied out for the caller either way.
        ReadOnlySpan<byte> payload;
        if (compressed != 0)
        {
            if (!TryInflate(data.Slice(o, payloadSize).ToArray(), out byte[]? inflated))
                return list;
            payload = inflated;
        }
        else
        {
            payload = data.Slice(o, payloadSize);
        }

        int po = 0;
        for (int i = 0; i < count && po + 6 <= payload.Length; i++)
        {
            // contentLen = size AFTER the int32 field (pkgId + body). Compare via
            // subtraction (the loop guarantees po+4 <= length) so a crafted huge
            // contentLen cannot overflow po+4+contentLen into a negative that
            // slips past the bound check and drives an out-of-bounds BlockCopy.
            int contentLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(po));
            if (contentLen < 2 || contentLen > payload.Length - po - 4)
                break;
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(po + 4));
            int bodyLen = contentLen - 2;
            list.Add((id, payload.Slice(po + 6, bodyLen).ToArray()));
            po += 4 + contentLen;
        }
        return list;
    }

    // Real server packages are well under a megabyte; the cap only exists so a
    // malformed or hostile compressed frame cannot decompression-bomb the host
    // (a few KB expanding to gigabytes would OOM all bots at once). Overshoot =
    // treat as a failed decode.
    private const int MaxInflatedBytes = 64 * 1024 * 1024;

    /// <summary>Try raw DEFLATE then zlib wrapper (Noemax DeflateOutputStream is raw DEFLATE).</summary>
    public static bool TryInflate(byte[] compressed, out byte[]? inflated)
    {
        inflated = null;
        // Scratch buffer comes from the shared pool: a fresh 64 KB rental per
        // compressed frame was steady GC churn on busy chunk streams.
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            // Attempt 0 = raw DEFLATE (Noemax DeflateOutputStream), 1 = zlib wrapper.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool zlib = attempt == 1;
                try
                {
                    using var input = new MemoryStream(compressed);
                    Stream dec = zlib
                        ? new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true)
                        : new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
                    using (dec)
                    using (var output = new MemoryStream())
                    {
                        int read;
                        bool overflow = false;
                        while ((read = dec.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            if (output.Length + read > MaxInflatedBytes) { overflow = true; break; }
                            output.Write(chunk, 0, read);
                        }
                        if (!overflow && output.Length > 0)
                        {
                            inflated = output.ToArray();
                            return true;
                        }
                    }
                }
                catch
                {
                    // try next format
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
        return false;
    }

    /// <summary>Upper bound on one length-prefixed wire string. Server strings
    /// are player names, console text and a handful of tokens; a megabyte is
    /// far past any real value and keeps a hostile length prefix from turning a
    /// single package into a gigabyte allocation.</summary>
    public const int MaxWireStringBytes = 1 << 20;

    /// <summary>Read a 7-bit-length-prefixed UTF-8 string, rejecting a length
    /// the body cannot hold before anything is allocated. BinaryReader.ReadString
    /// trusts the prefix, and these bodies come off the wire from a peer the
    /// client never authenticates: a 0x7FFFFFFF prefix made it allocate a
    /// multi-gigabyte string and took the whole cohort down with the
    /// OutOfMemory, which no catch around the parse can make safe.
    /// <paramref name="field"/> names the field in the failure message.</summary>
    public static string ReadBoundedString(BinaryReader r, string field)
    {
        long remaining = r.BaseStream.Length - r.BaseStream.Position;
        // 32 unsigned bits, accumulated in a long: the top group may legally
        // reach 0x0F, which as an int sets the sign bit (127 << 21 is already
        // 0xFE000000), and a negative length slipped past the "len > limit" bound
        // to reach ReadBytes as ArgumentOutOfRangeException('count') instead of
        // the contracted InvalidDataException. In long the value is the one the
        // sender meant, and the bound below rejects it.
        long len = 0;
        int shift = 0, b;
        do
        {
            if (remaining <= 0)
                throw new InvalidDataException($"{field}: string length prefix is truncated");
            b = r.ReadByte();
            remaining--;
            // 5 groups of 7 bits is the 32-bit range; a 6th group, or a top
            // group above 0x0F, is a prefix no valid sender writes.
            if (shift > 28 || (shift == 28 && (b & 0x7F) > 0x0F))
                throw new InvalidDataException($"{field}: string length prefix overflows 32 bits");
            len |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);

        long limit = Math.Min(MaxWireStringBytes, remaining);
        if (len > limit)
            throw new InvalidDataException($"{field}: string length {len} exceeds {limit} available bytes");
        return Encoding.UTF8.GetString(r.ReadBytes((int)len));
    }

    public static (VersionInfo version, string[] mappings, bool useEac) ParsePackageIdsBody(byte[] body)
    {
        using var ms = new MemoryStream(body);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        var ver = ReadVersion(r);
        int n = r.ReadInt32();
        // Stock V3.5.0 (b16) advertises 190 entries (unchanged from V3.4.0,
        // see StockWireIds); the bound below is a safety cap, not that count. A
        // hostile count used to allocate a multi-gigabyte string array before the
        // body was validated.
        if (n < 0 || n > MaxPackageMappings || n > ms.Length - ms.Position - 2)
            throw new InvalidDataException($"PackageIds mapping count {n} exceeds body or limit {MaxPackageMappings}");
        var maps = new string[n];
        for (int i = 0; i < n; i++)
            maps[i] = ReadBoundedString(r, "PackageIds mapping");
        bool eac = r.ReadBoolean();
        bool hasHost = r.ReadBoolean();
        if (hasHost)
        {
            // skip platform user + token
            if (r.ReadByte() != 0)
            {
                r.ReadByte();
                _ = ReadBoundedString(r, "PackageIds platform user");
                _ = ReadBoundedString(r, "PackageIds platform token");
            }
            _ = ReadBoundedString(r, "PackageIds host");
        }
        return (ver, maps, eac);
    }

    public static (bool allowed, string data) ParseLoginAnswerBody(byte[] body)
    {
        using var ms = new MemoryStream(body);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        bool allowed = r.ReadBoolean();
        string data = ReadBoundedString(r, "LoginAnswer data");
        return (allowed, data);
    }

    /// <summary>NetPackagePlayerDenied body after packageId: reason:i32, api:i32, banUntil:i64, custom:string.</summary>
    public static (int reason, string custom) ParsePlayerDeniedBody(byte[] body)
    {
        using var ms = new MemoryStream(body);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        int reason = r.ReadInt32();
        _ = r.ReadInt32();
        _ = r.ReadInt64();
        string custom = ReadBoundedString(r, "PlayerDenied custom");
        return (reason, custom);
    }

    public static (int entityId, int x, int y, int z) ParseSpawnedBody(byte[] body)
    {
        using var ms = new MemoryStream(body);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        int reason = r.ReadInt32();
        int x = r.ReadInt32();
        int y = r.ReadInt32();
        int z = r.ReadInt32();
        int entityId = r.ReadInt32();
        _ = reason;
        return (entityId, x, y, z);
    }

    /// <summary>Body layout of NetPackageEntityPosAndRot, fixed width:
    /// entityId:i32, pos x/y/z:f32, bUseQRotation:u8, rotation (3 f32 euler or
    /// 4 f32 quaternion), onGround:u8. Offsets are constants because nothing
    /// in the body is variable-length.</summary>
    internal const int PosAndRotUseQOffset = 16;
    internal const int PosAndRotOnGroundEulerOffset = 29;
    internal const int PosAndRotOnGroundQuatOffset = 33;

    public static (int entityId, float x, float y, float z, bool onGround) ParsePosAndRotBody(byte[] body)
    {
        // Minimum non-quaternion body = int32 id + 3 floats + useQ + 3 floats +
        // onGround = 30 bytes. Reject short bodies up front so a truncated server
        // packet returns a harmless sentinel (id 0 is never our entity) instead
        // of throwing EndOfStreamException per packet. The rarer useQ=true path
        // (34 bytes) is still guarded by the caller's try/catch.
        if (body == null || body.Length < 30)
            return (0, 0f, 0f, 0f, false);
        // One of the highest-volume packages on a busy world, decoded for every
        // entity the server moves: read the fixed-width fields straight off the
        // span. A MemoryStream plus BinaryReader per packet was steady receive-
        // path garbage at cohort scale, and the rotation block is discarded
        // here, so only the onGround offset depends on the rotation form.
        var span = body.AsSpan();
        bool useQ = span[PosAndRotUseQOffset] != 0;
        int onGroundOffset = useQ
            ? PosAndRotOnGroundQuatOffset
            : PosAndRotOnGroundEulerOffset;
        if (span.Length < onGroundOffset + 1)
            throw new EndOfStreamException(
                $"PosAndRot body declares {(useQ ? "quaternion" : "euler")} rotation "
                + $"but is {span.Length} bytes");
        return (
            BinaryPrimitives.ReadInt32LittleEndian(span),
            BinaryPrimitives.ReadSingleLittleEndian(span.Slice(4)),
            BinaryPrimitives.ReadSingleLittleEndian(span.Slice(8)),
            BinaryPrimitives.ReadSingleLittleEndian(span.Slice(12)),
            span[onGroundOffset] != 0);
    }

    public static (int entityId, ushort flags) ParseAliveFlagsBody(byte[] body)
    {
        // Fixed 6-byte body, decoded per alive-flags package on the mock
        // server's poll loop: no stream and no reader per call.
        if (body.Length < 6)
            throw new EndOfStreamException($"AliveFlags body is {body.Length} bytes, want 6");
        var span = body.AsSpan();
        return (
            BinaryPrimitives.ReadInt32LittleEndian(span),
            BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4)));
    }

    /// <summary>
    /// Matches VersionInformation.LongStringNoBuild (VersionAuthorizer compares this).
    /// For EGameReleaseType.V with Major &gt;= 3 the stored Minor is packed:
    ///   display = "{V} {Major}.{Minor/10}.{Minor%10}"  e.g. Minor=1 → "V 3.0.1"
    /// Older paths use "{Release} {Major}.{Minor}".
    /// </summary>
    public static string VersionLongString(VersionInfo v)
    {
        string release = v.ReleaseType == 0 ? "Alpha" : "V";
        if (v.ReleaseType == 1 && v.Major >= 3)
        {
            int mid = v.Minor / 10;
            int patch = v.Minor % 10;
            return $"{release} {v.Major}.{mid}.{patch}";
        }
        return $"{release} {v.Major}.{v.Minor}";
    }
}
