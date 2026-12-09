#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class UiRenderFailureTests
{
    [Fact]
    public async Task RepeatedWpfRenderFailureShowsOneNoticeAndOtherErrorsStillSurface()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var exceptionNotice = new HD2ModManager.App.UiExceptionNotice();
                var notices = new List<string>();
                dispatcher.UnhandledException += (_, args) =>
                {
                    if (exceptionNotice.GetMessage(args.Exception) is { } message)
                        notices.Add(message);
                    args.Handled = true;
                };

                dispatcher.BeginInvoke(new Action(ThrowRenderFailure));
                dispatcher.BeginInvoke(new Action(ThrowRenderFailure));
                dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("其他界面错误")));
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                Dispatcher.Run();

                Assert.Collection(notices,
                    message => Assert.Contains("界面渲染失败", message),
                    message => Assert.Contains("其他界面错误", message));
                finished.SetResult();
            }
            catch (Exception exception)
            {
                finished.SetException(exception);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void ThrowRenderFailure()
        => throw new COMException("UCEERR_RENDERTHREADFAILURE", unchecked((int)0x88980406));

}
#endif
