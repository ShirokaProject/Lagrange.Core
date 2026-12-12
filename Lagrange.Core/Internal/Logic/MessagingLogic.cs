using Lagrange.Core.Common.Entity;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Logic;

internal class MessagingLogic(BotContext context) : ILogic
{
    private readonly MessagePacker _packer = new(context);

    public Task<BotMessage> Parse(CommonMessage msg) => _packer.Parse(msg);

    internal Task<BotMessage> ParsePushAsync(CommonMessage msg) => _packer.ParsePushAsync(msg);

    public Task<CommonMessage> BuildFake(BotMessage msg) => _packer.BuildFake(msg);

    public async Task<ReadOnlyMemory<byte>?> GetRawMessage(long peerUin, ulong sequence, bool group)
    {
        List<CommonMessage> messages;
        if (group)
        {
            var response = await context.EventContext.SendEvent<GetGroupMessageEventResp>(
                new GetGroupMessageEventReq(peerUin, sequence, sequence));
            messages = response.Chains;
        }
        else
        {
            messages = await GetPrivateMessageChains(peerUin, sequence, sequence);
        }

        // No segment conversion or media downloads: unknown elements remain accessible.
        var message = messages.FirstOrDefault(m => m.ContentHead.Sequence == sequence ||
            !group && m.ContentHead.ClientSequence == sequence);
        if (message is null || message.RawData.IsEmpty) return null;
        return message.RawData;
    }

    public async Task<List<BotMessage>> GetGroupMessage(long groupUin, ulong startSequence, ulong endSequence)
    {
        var result = await context.EventContext.SendEvent<GetGroupMessageEventResp>(new GetGroupMessageEventReq(groupUin, startSequence, endSequence));
        var messages = new List<BotMessage>(result.Chains.Count);
        foreach (var chain in result.Chains) messages.Add(await Parse(chain));
        return messages;
    }

    public async Task<List<BotMessage>> GetRoamMessage(long peerUin, uint time, uint count)
    {
        var peerUid = (await ResolvePrivateMessageContact(peerUin)).Uid;
        var result = await context.EventContext.SendEvent<GetRoamMessageEventResp>(new GetRoamMessageEventReq(peerUid, time, count));
        var messages = new List<BotMessage>(result.Chains.Count);
        foreach (var chain in result.Chains) messages.Add(await _packer.ParsePrivateHistoryAsync(chain));
        return messages;
    }

    public async Task<List<BotMessage>> GetC2CMessage(long peerUin, ulong startSequence, ulong endSequence)
    {
        var chains = await GetPrivateMessageChains(peerUin, startSequence, endSequence);
        var messages = new List<BotMessage>(chains.Count);
        foreach (var chain in chains) messages.Add(await _packer.ParsePrivateHistoryAsync(chain));
        return messages;
    }

    private async Task<List<CommonMessage>> GetPrivateMessageChains(long peerUin, ulong startSequence, ulong endSequence)
    {
        var peerUid = (await ResolvePrivateMessageContact(peerUin)).Uid;
        var single = startSequence == endSequence;
        List<CommonMessage> chains;
        try
        {
            var result = await context.EventContext.SendEvent<GetC2CMessageEventResp>(
                new GetC2CMessageEventReq(peerUid, startSequence, endSequence));
            chains = result.Chains;
        }
        catch (OperationException ex) when (single && ex.Result == 100000301)
        {
            // QQ can reject an otherwise valid private quote sequence with an empty-storage result.
            chains = [];
        }
        if (!single) return chains;

        var exact = FindMatch(chains);
        if (exact is not null) return [exact];

        // Search at most 300 recent records; SourceMsg may identify the client sequence.
        // Keep CommonMessage bytes intact and defer all entity/media processing until a match.
        uint time = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        uint random = 0;
        var seen = new HashSet<(uint Time, uint Random)>();
        for (var page = 0; page < 10 && seen.Add((time, random)); page++)
        {
            context.MessageOperationCancellation.ThrowIfCancellationRequested();
            var result = await context.EventContext.SendEvent<GetRoamMessageEventResp>(
                new GetRoamMessageEventReq(peerUid, time, 30) { Random = random });
            exact = FindMatch(result.Chains);
            if (exact is not null) return [exact];
            if (result.IsComplete || result.Timestamp == 0 || result.Chains.Count == 0) break;
            time = result.Timestamp;
            random = result.Random;
        }
        return [];

        CommonMessage? FindMatch(List<CommonMessage> messages)
        {
            CommonMessage? clientMatch = null;
            var ambiguous = false;
            foreach (var message in messages)
            {
                if (message.ContentHead.Type is not (166 or 208 or 529) ||
                    !(message.RoutingHead.FromUin == peerUin && message.RoutingHead.ToUin == context.BotUin ||
                      message.RoutingHead.FromUin == context.BotUin && message.RoutingHead.ToUin == peerUin)) continue;
                // Prefer the public message ID; only use an unambiguous nonzero client sequence as an alias.
                if (message.ContentHead.Sequence == startSequence) return message;
                if (startSequence == 0 || message.ContentHead.ClientSequence != startSequence) continue;
                if (clientMatch is not null) ambiguous = true;
                clientMatch = message;
            }
            return ambiguous ? null : clientMatch;
        }
    }

    public async Task<BotMessage> SendFriendMessage(long friendUin, MessageChain chain)
    {
        var friend = await ResolvePrivateMessageContact(friendUin);
        var self = await ResolvePrivateMessageContact(context.BotUin);
        var message = await BuildMessage(chain, self, friend);
        var result = await SubmitMessageAsync(message);

        if (result == null) throw new InvalidOperationException();
        if (result.Result != 0) throw new OperationException(result.Result, result.ErrMsg);

        message.Sequence = result.Sequence;
        message.Time = result.SendTime;

        return message;
    }

    private async Task<BotFriend> ResolvePrivateMessageContact(long uin)
    {
        var cached = context.CacheContext.ResolveCachedFriend(uin);
        if (cached is { Uid.Length: > 0 }) return cached;

        var uid = uin == context.BotUin ? context.Keystore.Uid : context.CacheContext.ResolveCachedUid(uin);
        if (string.IsNullOrEmpty(uid)) uid = context.CacheContext.ResolveCachedUid(uin);
        if (!string.IsNullOrEmpty(uid))
            return new BotFriend(uin, string.Empty, uid, string.Empty, string.Empty, string.Empty, null!);

        return await context.CacheContext.ResolveFriend(uin) ?? throw new InvalidTargetException(uin);
    }

    public async Task<BotMessage> SendGroupMessage(long groupUin, MessageChain chain)
    {
        var (group, self) = await context.CacheContext.ResolveMember(groupUin, context.BotUin) ?? throw new InvalidTargetException(context.BotUin, groupUin);
        var message = await BuildMessage(chain, self, group);
        var result = await SubmitMessageAsync(message);

        if (result == null) throw new InvalidOperationException();
        if (result.Result != 0) throw new OperationException(result.Result, result.ErrMsg);

        message.Sequence = result.Sequence;
        message.Time = result.SendTime;

        return message;
    }

    private async ValueTask<SendMessageEventResp> SubmitMessageAsync(BotMessage message)
    {
        var trace = System.Diagnostics.Activity.Current;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        SendMessageEventResp result;
        try
        {
            result = await context.EventContext.SendEvent<SendMessageEventResp>(new SendMessageEventReq(message));
        }
        catch (LagrangeException ex) when (ex.InnerException is not null)
        {
            context.LogWarning(nameof(MessagingLogic), "trace={0} QQ send request failed elapsed_ms={1:F0}",
                ex, trace?.TraceId.ToString() ?? "-", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }

        if (trace is not null)
            context.LogDebug(nameof(MessagingLogic), "trace={0} QQ send response code={1} elapsed_ms={2:F0}",
                trace.TraceId, result?.Result, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result!;
    }

    public Task RecallMessage(BotMessage message)
    {
        return message.Contact switch
        {
            BotGroupMember member => context.EventContext.SendEvent<GroupRecallMsgEventResp>(
                new GroupRecallMsgEventReq(
                    member.Group.GroupUin,
                    message.Sequence
                )
            ).AsTask(),
            BotFriend friend => context.EventContext.SendEvent<C2CRecallMsgEventResp>(new C2CRecallMsgEventReq(
                friend.Uin == context.BotUin ? message.Receiver.Uid : friend.Uid,
                message.Sequence,
                message.ClientSequence,
                message.Random,
                (uint)message.Time
            )).AsTask(),
            _ => throw new NotImplementedException(),
        };
    }

    public Task SetEssenceMessage(BotMessage message)
    {
        if (message.Contact is not BotGroupMember member) throw new ArgumentException("Only group messages can be set as essence messages.", nameof(message));

        return SetEssenceMessage(member.Group.GroupUin, message.Sequence, message.Random);
    }

    public Task RemoveEssenceMessage(BotMessage message)
    {
        if (message.Contact is not BotGroupMember member) throw new ArgumentException("Only group messages can be removed from essence messages.", nameof(message));

        return RemoveEssenceMessage(member.Group.GroupUin, message.Sequence, message.Random);
    }

    public Task SetEssenceMessage(long groupUin, ulong sequence, uint random)
    {
        return context.EventContext.SendEvent<SetEssenceMessageEventResp>(new SetEssenceMessageEventReq(groupUin, sequence, random)).AsTask();
    }

    public Task RemoveEssenceMessage(long groupUin, ulong sequence, uint random)
    {
        return context.EventContext.SendEvent<RemoveEssenceMessageEventResp>(new RemoveEssenceMessageEventReq(groupUin, sequence, random)).AsTask();
    }

    private async Task<BotMessage> BuildMessage(MessageChain chain, BotContact contact, BotContact receiver)
    {
        uint random = (uint)Random.Shared.Next();
        var message = new BotMessage(chain, contact, receiver, DateTimeOffset.Now.ToUnixTimeSeconds())
        {
            Random = random,
            MessageId = (0x10000000ul << 32) | random
        };

        foreach (var entity in chain)
        {
            await entity.Preprocess(context, message);
        }

        return message;
    }
}
