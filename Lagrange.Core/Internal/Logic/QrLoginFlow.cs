using Lagrange.Core.Internal.Events.Login;

namespace Lagrange.Core.Internal.Logic;

internal static class QrLoginFlow
{
    public static async Task<bool> Run(Func<Task<TransEmp12EventResp>> query,
        Func<TransEmp12EventResp, Task<bool>> confirm, Func<TransEmp12EventResp.TransEmpState, Task> onState,
        CancellationToken token, TimeSpan? interval = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var response = await query().WaitAsync(token);
            // A canceled scan must never exchange tickets from a late query response.
            token.ThrowIfCancellationRequested();
            await onState(response.State).WaitAsync(token);
            switch (response.State)
            {
                case TransEmp12EventResp.TransEmpState.Confirmed:
                    if (response.Data is null) throw new InvalidDataException("Confirmed QR code has no login tickets.");
                    token.ThrowIfCancellationRequested();
                    return await confirm(response).WaitAsync(token);
                case TransEmp12EventResp.TransEmpState.Canceled:
                case TransEmp12EventResp.TransEmpState.Invalid:
                case TransEmp12EventResp.TransEmpState.CodeExpired:
                    return false;
            }

            // Delay after the response, keeping only one query/exchange in flight.
            await Task.Delay(interval ?? TimeSpan.FromSeconds(2), token);
        }
    }
}
