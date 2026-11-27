using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Services.System;

[EventSubscribe<FetchFriendsEventReq>(Protocols.All)]
[Service("OidbSvcTrpcTcp.0xfd4_1")]
internal class FetchFriendsService : OidbService<FetchFriendsEventReq, FetchFriendsEventResp, IncPullRequest, IncPullResponse>
{
    protected override uint Command => 0xfd4;

    protected override uint Service => 1;

    protected override Task<IncPullRequest> ProcessRequest(FetchFriendsEventReq request, BotContext context)
    {
        return Task.FromResult(new IncPullRequest
        {
            ReqCount = 300,
            LocalSeq = 13,
            Cookie = request.Cookie,
            Flag = 1,
            ProxySeq = int.MaxValue,
            RequestBiz =
            [
                new IncPullRequestBiz { BizType = 1, BizData = new IncPullRequestBizBusi { ExtBusi = [103, 102, 20002, 27394, 20009, 20037] } },
                new IncPullRequestBiz { BizType = 4, BizData = new IncPullRequestBizBusi { ExtBusi = [100, 101, 102] } }
            ],
            ExtSnsFlagKey = [13578, 13579, 13573, 13572, 13568],
            ExtPrivateIdListKey = [4051]
        });
    }

    protected override Task<FetchFriendsEventResp> ProcessResponse(IncPullResponse response, BotContext context)
    {
        var friends = new List<BotFriend>();
        var categories = response.Category.Select(t => new BotFriendCategory(t.CategoryId, t.CategoryName, t.CategoryMemberCount, t.CatogorySortId)).ToList();
        var categoryMap = categories.ToDictionary(t => t.Id, t => t);

        foreach (var f in response.FriendList)
        {
            var profile = f.SubBiz?.GetValueOrDefault(1);
            var text = profile?.Data;
            var numbers = profile?.NumData;
            var category = categoryMap.GetValueOrDefault(f.CategoryId)
                ?? new BotFriendCategory(f.CategoryId, string.Empty, 0, 0);
            var friend = new BotFriend(f.Uin, text?.GetValueOrDefault(20002) ?? string.Empty, f.Uid,
                text?.GetValueOrDefault(103) ?? string.Empty, text?.GetValueOrDefault(102) ?? string.Empty,
                text?.GetValueOrDefault(27394) ?? string.Empty, category)
            {
                Age = numbers?.GetValueOrDefault(20037) ?? 0,
                Gender = (BotGender)(numbers?.GetValueOrDefault(20009) ?? 0)
            };
            friends.Add(friend);
        }

        return Task.FromResult(new FetchFriendsEventResp(friends, categories, response.Cookie));
    }
}