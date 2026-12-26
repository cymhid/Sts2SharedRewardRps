using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Runs;
using SharedRewardRps.Config;

namespace SharedRewardRps.Net;

internal readonly record struct DraftRoom(int Act, int Column, int Row, int Room)
{
    internal static DraftRoom From(RunLocation location) => new(location.mapLocation.actIndex,
        location.mapLocation.coord?.col ?? -1, location.mapLocation.coord?.row ?? -1, location.roomId ?? -1);
}

internal enum DraftKind : byte { Relic, Card }

internal interface IRewardMessage;

internal sealed record CancelRequest : IRewardMessage;
internal sealed record PrepareCommit : IRewardMessage;
internal sealed record CommitReady : IRewardMessage;
internal sealed record Hello : IRewardMessage;
internal sealed record ConfigSync(RuntimeConfigSnapshot Config, bool Draft) : IRewardMessage;
internal sealed record Ready(ulong Fingerprint) : IRewardMessage;
internal sealed record RoundOpen(int[] Active, int[] Items, int ElapsedSeconds = 0) : IRewardMessage;
internal sealed record Vote(int Seat, int Item, uint Revision) : IRewardMessage;
internal sealed record TimeoutSkip(int Seat, bool Disconnected) : IRewardMessage;
internal sealed record RoundAck : IRewardMessage;
internal sealed record RoundResolved(DraftAward[] Awards, WireFight[] Fights, int[] AutoSkipped) : IRewardMessage;
internal sealed record WireFight(int Item, int Winner, int[] Seats, RelicPickingFightMove?[][] Rounds);

internal sealed record Packet(DraftRoom Room, DraftKind Kind, int Slot, int Round, IRewardMessage Message, int Generation = 0);
internal readonly record struct CardAlternativeChoice(int Seat, int Option);
internal sealed record DraftCommit(DraftRoom Room, DraftKind Kind, ulong Fingerprint, DraftSlotCommit[] Slots);
internal sealed record DraftSlotCommit(int[] Recipients, CardAlternativeChoice[] Alternatives);

internal static class SidecarMessages
{
    internal const int MaxSlots = 1024;
    // RitsuLib v0.6.16 negotiates at most 16 participants, including the host.
    internal const int MaxSeats = 16;
    internal const int MaxItems = 128;
    internal const int MaxShownTies = 4;
    internal const int MaxFightRounds = MaxSeats - 1 + MaxShownTies;
    private const int CommitHeaderBytes = 27;

    internal static int CommitSize(IEnumerable<int> itemCounts, int alternativeSeats = 0) =>
        CommitHeaderBytes + itemCounts.Sum(count => 4 + count * sizeof(int) + alternativeSeats * 2 * sizeof(int));

    private enum Opcode : byte
    {
        Hello = 1, ConfigSync, Ready, RoundOpen, Vote, TimeoutSkip, RoundResolved, RoundAck, CancelRequest, PrepareCommit, CommitReady
    }

    internal static byte[] Encode(Packet packet) => Write(writer =>
    {
        WriteRoom(writer, packet.Room);
        writer.Write((byte)packet.Kind);
        writer.Write(packet.Slot);
        writer.Write(packet.Round);
        writer.Write(packet.Generation);

        switch (packet.Message)
        {
            case CancelRequest: writer.Write((byte)Opcode.CancelRequest); break;
            case PrepareCommit: writer.Write((byte)Opcode.PrepareCommit); break;
            case CommitReady: writer.Write((byte)Opcode.CommitReady); break;
            case Hello: writer.Write((byte)Opcode.Hello); break;
            case ConfigSync m:
                writer.Write((byte)Opcode.ConfigSync);
                writer.Write(m.Config.Enabled);
                writer.Write(m.Config.EnableSharedCards);
                writer.Write(m.Config.EnableSharedRelics);
                writer.Write(m.Config.AllowCrossClassCards);
                writer.Write((byte)m.Config.LoserBehavior);
                writer.Write(m.Config.PickTimeoutSeconds);
                writer.Write(m.Config.RedistributeDisconnected);
                writer.Write(m.Draft);
                break;
            case Ready m:
                writer.Write((byte)Opcode.Ready);
                writer.Write(m.Fingerprint);
                break;
            case RoundOpen m:
                writer.Write((byte)Opcode.RoundOpen);
                WriteArray(writer, m.Active, writer.Write);
                WriteArray(writer, m.Items, writer.Write);
                writer.Write(m.ElapsedSeconds);
                break;
            case Vote m:
                writer.Write((byte)Opcode.Vote);
                writer.Write(m.Seat);
                writer.Write(m.Item);
                writer.Write(m.Revision);
                break;
            case TimeoutSkip m:
                writer.Write((byte)Opcode.TimeoutSkip);
                writer.Write(m.Seat);
                writer.Write(m.Disconnected);
                break;
            case RoundResolved m:
                writer.Write((byte)Opcode.RoundResolved);
                WriteArray(writer, m.Awards, award =>
                {
                    writer.Write(award.Item);
                    writer.Write(award.Seat);
                    writer.Write((byte)award.Type);
                });
                WriteArray(writer, m.Fights, fight =>
                {
                    writer.Write(fight.Item);
                    writer.Write(fight.Winner);
                    WriteArray(writer, fight.Seats, writer.Write);
                    WriteArray(writer, fight.Rounds, moves => WriteArray(writer, moves,
                        move => writer.Write(move.HasValue ? (byte)move.Value : byte.MaxValue)));
                });
                WriteArray(writer, m.AutoSkipped, writer.Write);
                break;
            case RoundAck: writer.Write((byte)Opcode.RoundAck); break;
            default: throw new InvalidDataException("Unknown rewards message.");
        }
    });

    internal static Packet Decode(ReadOnlySpan<byte> bytes) => Read(bytes, reader =>
    {
        var room = ReadRoom(reader);
        var kind = ReadEnum<DraftKind>(reader.ReadByte());
        int slot = reader.ReadInt32();
        int round = reader.ReadInt32();
        int generation = reader.ReadInt32();
        if (generation is < 0 or > MaxSeats)
            throw new InvalidDataException("Invalid draft generation.");
        IRewardMessage message = (Opcode)reader.ReadByte() switch
        {
            Opcode.CancelRequest => new CancelRequest(),
            Opcode.PrepareCommit => new PrepareCommit(),
            Opcode.CommitReady => new CommitReady(),
            Opcode.Hello => new Hello(),
            Opcode.ConfigSync => ReadConfig(reader),
            Opcode.Ready => new Ready(reader.ReadUInt64()),
            Opcode.RoundOpen => new RoundOpen(ReadArray(reader, MaxSeats, reader.ReadInt32), ReadArray(reader, MaxItems, reader.ReadInt32),
                Math.Clamp(reader.ReadInt32(), 0, ModSettingsModel.MaxTimeout)),
            Opcode.Vote => new Vote(reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32()),
            Opcode.TimeoutSkip => new TimeoutSkip(reader.ReadInt32(), reader.ReadBoolean()),
            Opcode.RoundAck => new RoundAck(),
            Opcode.RoundResolved => new RoundResolved(
                ReadArray(reader, MaxSeats, () => new DraftAward(reader.ReadInt32(), reader.ReadInt32(),
                    ReadEnum<RelicPickingResultType>(reader.ReadByte()))),
                ReadArray(reader, MaxSeats / 2, () => ReadFight(reader)),
                ReadArray(reader, MaxSeats, reader.ReadInt32)),
            _ => throw new InvalidDataException("Unknown rewards opcode.")
        };
        return new Packet(room, kind, slot, round, message, generation);
    });

    internal static byte[] EncodeCommit(DraftCommit commit) => Write(writer =>
    {
        WriteRoom(writer, commit.Room);
        writer.Write((byte)commit.Kind);
        writer.Write(commit.Fingerprint);
        WriteArray(writer, commit.Slots, slot =>
        {
            WriteArray(writer, slot.Recipients, writer.Write);
            WriteArray(writer, slot.Alternatives, choice =>
            {
                writer.Write(choice.Seat);
                writer.Write(choice.Option);
            });
        });
    });

    internal static DraftCommit DecodeCommit(ReadOnlySpan<byte> bytes) => Read(bytes, reader =>
    {
        var room = ReadRoom(reader);
        var kind = ReadEnum<DraftKind>(reader.ReadByte());
        ulong fingerprint = reader.ReadUInt64();
        var slots = ReadArray(reader, MaxSlots, () => new DraftSlotCommit(
            ReadArray(reader, kind == DraftKind.Card ? MaxItems : MaxSeats, reader.ReadInt32),
            ReadArray(reader, kind == DraftKind.Card ? MaxSeats : 0,
                () => new CardAlternativeChoice(reader.ReadInt32(), reader.ReadInt32()))));
        return new DraftCommit(room, kind, fingerprint, slots);
    });

    private static WireFight ReadFight(BinaryReader reader)
    {
        int item = reader.ReadInt32();
        int winner = reader.ReadInt32();
        int[] seats = ReadArray(reader, MaxSeats, reader.ReadInt32);
        var rounds = ReadArray(reader, MaxFightRounds, () => ReadArray(reader, seats.Length, () =>
        {
            byte move = reader.ReadByte();
            return move == byte.MaxValue ? (RelicPickingFightMove?)null : ReadEnum<RelicPickingFightMove>(move);
        }));
        if (seats.Length < 2 || seats.Distinct().Count() != seats.Length || !seats.Contains(winner)
            || rounds.Length == 0 || rounds.Any(moves => moves.Length != seats.Length))
            throw new InvalidDataException("Invalid rewards fight dimensions.");

        return new(item, winner, seats, rounds);
    }

    private static ConfigSync ReadConfig(BinaryReader reader)
    {
        bool enabled = reader.ReadBoolean();
        bool cards = reader.ReadBoolean();
        bool relics = reader.ReadBoolean();
        bool crossClass = reader.ReadBoolean();
        var behavior = ReadEnum<LoserBehavior>(reader.ReadByte());
        int timeout = reader.ReadInt32();
        if (timeout != 0 && timeout is < ModSettingsModel.MinTimeout or > ModSettingsModel.MaxTimeout)
            throw new InvalidDataException("Invalid rewards timeout.");

        return new(new(enabled, cards, relics, crossClass, behavior, timeout, reader.ReadBoolean()), reader.ReadBoolean());
    }

    private static byte[] Write(Action<BinaryWriter> action)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        action(writer);
        return stream.ToArray();
    }

    private static T Read<T>(ReadOnlySpan<byte> bytes, Func<BinaryReader, T> decode)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        T result = decode(reader);
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Trailing reward message data.");

        return result;
    }

    private static T ReadEnum<T>(byte value) where T : struct, Enum =>
        Enum.ToObject(typeof(T), value) is T result && Enum.IsDefined(result) ? result
            : throw new InvalidDataException($"Invalid {typeof(T).Name}.");

    private static void WriteArray<T>(BinaryWriter writer, T[] values, Action<T> write)
    {
        writer.Write(checked((ushort)values.Length));
        foreach (T value in values)
            write(value);
    }

    private static T[] ReadArray<T>(BinaryReader reader, int max, Func<T> read)
    {
        int count = reader.ReadUInt16();
        if (count > max)
            throw new InvalidDataException("Reward array exceeds protocol limits.");

        var result = new T[count];
        for (int i = 0; i < count; i++)
            result[i] = read();

        return result;
    }

    private static void WriteRoom(BinaryWriter writer, DraftRoom room)
    {
        writer.Write(room.Act);
        writer.Write(room.Column);
        writer.Write(room.Row);
        writer.Write(room.Room);
    }

    private static DraftRoom ReadRoom(BinaryReader reader) =>
        new(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
}
