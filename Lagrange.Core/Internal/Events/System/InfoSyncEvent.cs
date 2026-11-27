using Lagrange.Core.Events;

namespace Lagrange.Core.Internal.Events.System;

internal class InfoSyncEventReq(bool refresh = false) : ProtocolEvent
{
    public bool Refresh { get; } = refresh;
}

internal class InfoSyncEventResp(string message) : ProtocolEvent
{
    public string Message { get; } = message;
}