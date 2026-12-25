using System.Buffers.Binary;
using System.Text;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Services.System;

[EventSubscribe<FetchStrangerByUinEventReq>(Protocols.All)]
[EventSubscribe<FetchStrangerByUidEventReq>(Protocols.All)]
[Service("OidbSvcTrpcTcp.0xfe1_2")]
internal class FetchStrangerService : BaseService<FetchStrangerEventReqBase, FetchStrangerEventResp>
{
    private static readonly uint Command = 0xfe1;

    private static readonly uint Service = 2;

    private static string Tag => $"OidbSvcTrpcTcp.0x{Command:X}_{Service}";

    public static readonly List<FetchStrangerRequestKey> Keys = [
        new() { Key = 101 },      // Avatar; Object
        new() { Key = 102 },      // Sign
        new() { Key = 103 },      // Remark
        new() { Key = 104 },      // Tag; Object
        new() { Key = 105 },      // Level
        new() { Key = 107 },      // Business List; Object
        new() { Key = 20002 },    // Nickname
        new() { Key = 20003 },    // Country
        new() { Key = 20004 },    // City
        new() { Key = 20006 },    // Home City
        new() { Key = 20009 },    // Gender; 1 Male 2 Female 255 Unknown
        new() { Key = 20011 },    // EMail
        new() { Key = 20016 },    // Desensitized mobile phone number
        new() { Key = 20020 },    // Municipal district
        new() { Key = 20021 },    // School
        new() { Key = 20026 },    // Registration Time; Only year, hour, minute, second
        new() { Key = 20031 },    // Birthday; 
        new() { Key = 20037 },    // Age
        new() { Key = 27394 },    // QID
    ];

    protected override ValueTask<ReadOnlyMemory<byte>> Build(FetchStrangerEventReqBase input, BotContext context)
    {
        return ValueTask.FromResult(input switch
        {
            FetchStrangerByUinEventReq req => ProtoHelper.Serialize(new Oidb
            {
                Command = Command,
                Service = Service,
                Body = ProtoHelper.Serialize(new FetchStrangerByUinRequest
                {
                    Uin = req.Uin,
                    Keys = Keys,
                }),
                Reserved = 1
            }),
            FetchStrangerByUidEventReq req => string.IsNullOrWhiteSpace(req.Uid)
                ? throw new ArgumentException("UID must not be empty.", nameof(input))
                : ProtoHelper.Serialize(new Oidb
                {
                    Command = Command,
                    Service = Service,
                    Body = ProtoHelper.Serialize(new FetchStrangerByUidRequest
                    {
                        Uid = req.Uid,
                        Keys = Keys,
                    })
                }),
            _ => throw new NotSupportedException(),
        });
    }

    protected override ValueTask<FetchStrangerEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var oidb = ProtoHelper.Deserialize<Oidb>(input.Span);
        if (oidb.Result != 0)
        {
            context.LogWarning(Tag, "Error: {0}, Message: {1}", null, oidb.Result, oidb.Message);
            throw new OperationException((int)oidb.Result, oidb.Message);
        }
        var response = ProtoHelper.Deserialize<FetchStrangerResponse>(oidb.Body.Span);

        var numbers = new Dictionary<ulong, ulong>();
        if (response.Body?.Properties?.NumberProperties is { } numberProperties)
        {
            foreach (var property in numberProperties)
                numbers[property.Key] = property.Value;
        }

        var bytes = new Dictionary<ulong, byte[]>();
        if (response.Body?.Properties?.BytesProperties is { } bytesProperties)
        {
            foreach (var property in bytesProperties)
                bytes[property.Key] = property.Value;
        }

        // Check exists
        if (!bytes.TryGetValue(20002, out byte[]? nicknameBytes))
        {
            throw new OperationException(-1, "Stranger not found");
        }

        // Birthday
        long? birthdayUnix = null;
        if (bytes.TryGetValue(20031, out byte[]? birthday) && birthday.Length >= 4)
        {
            int year = BinaryPrimitives.ReadUInt16BigEndian(birthday.AsSpan(0, 2));
            int month = birthday[2];
            int day = birthday[3];
            if (month is >= 1 and <= 12 && day is >= 1 and <= 31)
            {
                int safeYear = year is >= 1 and <= 9999 ? year : 1;
                if (day <= DateTime.DaysInMonth(safeYear, month))
                    birthdayUnix = new DateTimeOffset(safeYear, month, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            }
        }

        string ReadText(ulong key) => bytes.TryGetValue(key, out byte[]? data) ? Encoding.UTF8.GetString(data) : string.Empty;
        ulong ReadNumber(ulong key, ulong fallback = 0) => numbers.TryGetValue(key, out ulong value) ? value : fallback;

        return ValueTask.FromResult(new FetchStrangerEventResp(new BotStranger(
            response.Body?.Uin ?? 0,
            Encoding.UTF8.GetString(nicknameBytes),
            string.Empty, // Can't not get uid
            ReadText(102),
            ReadText(103),
            ReadNumber(105),
            (BotGender)ReadNumber(20009, (ulong)BotGender.Unset),
            (long)ReadNumber(20026),
            birthdayUnix,
            ReadNumber(20037),
            ReadText(27394),
            ReadText(20003),
            ReadText(20004),
            bytes.TryGetValue(20021, out byte[]? school) ? Encoding.UTF8.GetString(school) : null
        )));
    }
}