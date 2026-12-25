using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.Login;

namespace Lagrange.Core.Test.Logic;

public class NewDeviceVerifyFlowTest
{
    [Test]
    public async Task WaitsWhileSuccTokenIsEmptyThenConfirmsOnce()
    {
        var polls = 0;
        var confirmedTokens = new List<string>();
        var errors = new List<(long Code, string Info)>();

        var ok = await NewDeviceVerifyFlow.Run(
            _ =>
            {
                polls++;
                return Task.FromResult<NTNewDeviceQrCodeResponse?>(polls < 3
                    ? new NTNewDeviceQrCodeResponse { ActionStatus = "OK", StrNtSuccToken = "" }
                    : new NTNewDeviceQrCodeResponse { ActionStatus = "OK", StrNtSuccToken = "real-succ-token" });
            },
            (token, _) =>
            {
                confirmedTokens.Add(token);
                return Task.FromResult(true);
            },
            (code, info) => errors.Add((code, info)),
            CancellationToken.None,
            TimeSpan.FromMilliseconds(1));

        Assert.That(ok, Is.True);
        Assert.That(polls, Is.EqualTo(3));
        Assert.That(confirmedTokens, Is.EqualTo(new[] { "real-succ-token" }));
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public async Task StopsImmediatelyWhenConfirmFails()
    {
        var polls = 0;
        var confirms = 0;

        var ok = await NewDeviceVerifyFlow.Run(
            _ =>
            {
                polls++;
                return Task.FromResult<NTNewDeviceQrCodeResponse?>(new NTNewDeviceQrCodeResponse
                {
                    ActionStatus = "OK",
                    StrNtSuccToken = "token-1"
                });
            },
            (_, _) =>
            {
                confirms++;
                return Task.FromResult(false);
            },
            (_, _) => Assert.Fail("onError should not be invoked when confirm handles the failure"),
            CancellationToken.None,
            TimeSpan.FromMilliseconds(1));

        Assert.That(ok, Is.False);
        Assert.That(polls, Is.EqualTo(1));
        Assert.That(confirms, Is.EqualTo(1));
    }

    [Test]
    public async Task StopsAndReportsErrorWhenActionStatusIsNotOk()
    {
        var polls = 0;
        var confirmed = false;
        (long Code, string Info)? recorded = null;

        var ok = await NewDeviceVerifyFlow.Run(
            _ =>
            {
                polls++;
                return Task.FromResult<NTNewDeviceQrCodeResponse?>(new NTNewDeviceQrCodeResponse
                {
                    ActionStatus = "FAIL",
                    ErrorCode = 150022040,
                    ErrorInfo = "expired"
                });
            },
            (_, _) =>
            {
                confirmed = true;
                return Task.FromResult(true);
            },
            (code, info) => recorded = (code, info),
            CancellationToken.None,
            TimeSpan.FromMilliseconds(1));

        Assert.That(ok, Is.False);
        Assert.That(polls, Is.EqualTo(1));
        Assert.That(confirmed, Is.False);
        Assert.That(recorded, Is.EqualTo((150022040L, "expired")));
    }

    [Test]
    public void CancelsCleanlyWhileWaiting()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        Assert.CatchAsync<OperationCanceledException>(() => NewDeviceVerifyFlow.Run(
            _ => Task.FromResult<NTNewDeviceQrCodeResponse?>(new NTNewDeviceQrCodeResponse { ActionStatus = "OK", StrNtSuccToken = "" }),
            (_, _) => Task.FromResult(true),
            (_, _) => { },
            cts.Token,
            TimeSpan.FromMilliseconds(5)));
    }
}
