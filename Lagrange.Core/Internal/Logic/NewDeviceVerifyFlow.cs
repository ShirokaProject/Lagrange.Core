using Lagrange.Core.Internal.Packets.Login;

namespace Lagrange.Core.Internal.Logic;

internal static class NewDeviceVerifyFlow
{
    public static async Task<bool> Run(
        Func<CancellationToken, Task<NTNewDeviceQrCodeResponse?>> query,
        Func<string, CancellationToken, Task<bool>> confirm,
        Action<long, string> onError,
        CancellationToken token,
        TimeSpan? interval = null)
    {
        var delay = interval ?? TimeSpan.FromSeconds(2);
        while (true)
        {
            await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();

            var response = await query(token);
            if (response is null) continue;

            if (response.ActionStatus == "OK")
            {
                if (!string.IsNullOrEmpty(response.StrNtSuccToken))
                {
                    token.ThrowIfCancellationRequested();
                    return await confirm(response.StrNtSuccToken, token);
                }

                // Still waiting for user verification on the device link.
                continue;
            }

            onError(response.ErrorCode, response.ErrorInfo ?? response.ActionStatus ?? "New device verification failed");
            return false;
        }
    }
}
