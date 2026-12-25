using Lagrange.Core.Common.Entity;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Packets.Service;

internal static class NTV2RichMedia
{
    public static NTV2RichMediaReq BuildDownloadReq(BotMessage @struct, RichMediaEntityBase entity, DownloadExt ext, string? fallbackUid = null)
    {
        if (entity.MsgInfo == null) throw new InvalidOperationException("MsgInfo is null");

        return new NTV2RichMediaReq
        {
            ReqHead = BuildHead(@struct, entity, 200, fallbackUid),
            Download = new DownloadReq { Node = entity.MsgInfo.MsgInfoBody[0].Index, Download = ext }
        };
    }
    
    public static NTV2RichMediaReq BuildUploadReq(
        BotMessage @struct,
        RichMediaEntityBase entity, ExtBizInfo ext,
        string? fallbackUid = null,
        params (uint, RichMediaEntityBase)[] subFileInfos)
    {
        if (entity.Stream == null) throw new InvalidOperationException("Stream is null");
        
        return new NTV2RichMediaReq
        {
            ReqHead = BuildHead(@struct, entity, 100, fallbackUid),
            Upload = new UploadReq
            {
                UploadInfo = 
                [
                    new UploadInfo
                    {
                        FileInfo = BuildFileInfo(entity),
                        SubFileType = 0
                    }, 
                    ..subFileInfos.Select(x => new UploadInfo
                    { 
                        FileInfo = BuildFileInfo(x.Item2), 
                        SubFileType = x.Item1
                    })
                ],
                TryFastUploadCompleted = true,
                SrvSendMsg = false,
                ClientRandomId = (ulong)Random.Shared.Next(),
                CompatQMsgSceneType = @struct.IsGroup()? 2u : 1u ,
                ClientSeq = 10,
                ExtBizInfo = ext,
                NoNeedCompatMsg = false
            }
        };
    }

    private static MultiMediaReqHead BuildHead(BotMessage @struct, RichMediaEntityBase entity, uint cmd, string? fallbackUid)
    {
        var (request, business) = entity switch
        {
            ImageEntity => (2u, 1u),
            RecordEntity => (2u, 3u),
            VideoEntity { IsBubble: true } => (2u, 5u),
            VideoEntity => (2u, 2u),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };

        return new MultiMediaReqHead
        {
            Common = new CommonHead { RequestId = 1, Command = cmd },
            Scene = BuildSceneInfo(@struct.Contact, @struct.Receiver, request, business, fallbackUid),
            Client = new ClientMeta { AgentType = 2 }
        };
    }
    
    private static SceneInfo BuildSceneInfo(BotContact contact, BotContact? receiver, uint requestType, uint businessType, string? fallbackUid)
    {
        var sceneInfo = new SceneInfo
        {
            RequestType = requestType,
            BusinessType = businessType,
        };
        
        if (contact is BotGroupMember member)
        {
            sceneInfo.SceneType = 2;
            sceneInfo.Group = new GroupInfo { GroupUin = member.Group.GroupUin, };
        }
        else
        {
            var targetUid = !string.IsNullOrEmpty(contact.Uid)
                ? contact.Uid
                : !string.IsNullOrEmpty(receiver?.Uid)
                    ? receiver.Uid
                    : fallbackUid ?? string.Empty;
            sceneInfo.SceneType = 1;
            sceneInfo.C2C = new C2CUserInfo { TargetUid = targetUid, AccountType = 2 };
        }
        return sceneInfo;
    }

    private static FileInfo BuildFileInfo(RichMediaEntityBase entity)
    {
        if (entity.Stream == null) throw new InvalidOperationException("MsgInfo is null");
        
        var stream = entity.Stream.Value;
        string md5 = Convert.ToHexString(entity.Stream.Value.Md5());
        string sha1 = Convert.ToHexString(entity.Stream.Value.Sha1());
        var info = new FileInfo
        {
            FileSize = checked((uint)stream.Length),
            FileHash = md5,
            FileSha1 = sha1
        };

        switch (entity)
        {
            case ImageEntity:
            {
                Span<byte> fileHead = stackalloc byte[10240];
                stream.Seek(0, SeekOrigin.Begin);
                _ = stream.Read(fileHead);
                stream.Seek(0, SeekOrigin.Begin);

                var type = ImageHelper.Resolve(fileHead, out var size);
                info.Type = new FileType { Type = 1, PicFormat = (uint)type };
                info.Width = (uint)size.X;
                info.Height = (uint)size.Y;
                info.FileName = $"{md5}.{type switch
                {
                    ImageFormat.Jpeg => "jpg",
                    ImageFormat.Png => "png",
                    ImageFormat.Gif => "gif",
                    ImageFormat.Bmp => "bmp",
                    _ => "unknown"
                }}";
                info.Original = 1;
                break;
            }
            case RecordEntity record:
            {
                Span<byte> header = stackalloc byte[16];
                stream.Position = 0;
                var type = AudioFormat.Unknown;
                if (stream.Length >= header.Length)
                {
                    stream.ReadExactly(header);
                    type = AudioHelper.DetectAudio(header);
                }
                info.Type = new FileType { Type = 3, VoiceFormat = 1 };
                try
                {
                    info.Time = type switch
                    {
                        AudioFormat.TenSilkV3 => (uint)AudioHelper.GetSilkTime(stream, tencent: true),
                        AudioFormat.SilkV3 => (uint)AudioHelper.GetSilkTime(stream, tencent: false),
                        AudioFormat.Mp3 => record.RecordLength,
                        _ => 0
                    };
                }
                finally
                {
                    stream.Position = 0;
                }
                info.FileName = $"{md5}.{type switch
                {
                    AudioFormat.TenSilkV3 => "silk",
                    AudioFormat.SilkV3 => "silk",
                    // QQ wraps original MP3 audio in a PTT entry named .amr.
                    AudioFormat.Mp3 => "amr",
                    _ => "unknown"
                }}";
                break;
            }
            case VideoEntity video:
            {
                info.Type = new FileType { Type = video.IsBubble ? 5u : 2u };
                info.Width = (uint)video.VideoSize.X;
                info.Height = (uint)video.VideoSize.Y;
                info.Time = video.VideoLength;
                info.FileName = $"{md5}.mp4"; // default to mp4
                break;
            }
        }
        
        return info;
    }
}
