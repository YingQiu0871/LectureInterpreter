using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace LiveCaptionsTranslator
{
    // One copy at a time: a second copy would write the same settings and history files. The copy that is
    // already running is asked to bring its main window to the front, as the Windows version does.
    internal static class SingleInstance
    {
        private const string MUTEX_NAME = "LectureInterpreter.SingleInstance";
        private static readonly byte[] ActivateMessage = Encoding.UTF8.GetBytes("activate\n");

        private static Mutex? instanceMutex;
        private static CancellationTokenSource? listenCancel;
        private static Socket? listener;

        private static string SocketPath =>
            Path.Combine(Path.GetTempPath(), "lectureinterpreter-" + Environment.UserName + ".sock");

        // True: this copy runs. False: another copy is already running (and was asked to show itself).
        public static bool ClaimOrHandOff()
        {
            try
            {
                instanceMutex = new Mutex(true, MUTEX_NAME, out bool createdNew);
                if (createdNew)
                    return true;
            }
            catch (Exception)
            {
                // Better two copies than none.
                return true;
            }

            bool shown = NotifyRunningInstance();
            if (shown || !OtherInstanceEnded(TimeSpan.FromSeconds(5)))
            {
                if (!shown)
                    NotifyRunningInstance();
                return false;
            }
            return true;
        }

        public static void Listen(Window mainWindow)
        {
            StopListening();
            listenCancel = new CancellationTokenSource();
            var token = listenCancel.Token;
            _ = Task.Run(() => ListenLoop(mainWindow, token), token);
        }

        public static void StopListening()
        {
            try
            {
                listenCancel?.Cancel();
            }
            catch (Exception)
            {
            }
            try
            {
                listener?.Dispose();
            }
            catch (Exception)
            {
            }
            listener = null;
            listenCancel = null;
            TryDeleteSocket();
        }

        private static bool OtherInstanceEnded(TimeSpan timeout)
        {
            try
            {
                return instanceMutex != null && instanceMutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool NotifyRunningInstance()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    client.Connect(new UnixDomainSocketEndPoint(SocketPath));
                    client.Send(ActivateMessage);
                    return true;
                }
                catch (Exception)
                {
                    Thread.Sleep(100);
                }
            }
            return false;
        }

        private static void ListenLoop(Window mainWindow, CancellationToken token)
        {
            TryDeleteSocket();
            try
            {
                listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
                listener.Listen(4);
            }
            catch (Exception)
            {
                return;
            }

            while (!token.IsCancellationRequested)
            {
                Socket? client = null;
                try
                {
                    client = listener.Accept();
                    var buffer = new byte[64];
                    int read = client.Receive(buffer);
                    if (read > 0)
                    {
                        Dispatcher.UIThread.Post(() => Activate(mainWindow));
                    }
                }
                catch (Exception)
                {
                    if (token.IsCancellationRequested)
                        break;
                }
                finally
                {
                    client?.Dispose();
                }
            }
        }

        private static void Activate(Window window)
        {
            try
            {
                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.Show();
                window.Activate();
                // A brief topmost pulse brings the window forward on window managers that ignore Activate.
                bool topmost = window.Topmost;
                window.Topmost = true;
                window.Topmost = topmost;
            }
            catch (Exception)
            {
                // Best effort: the running copy stays where it is.
            }
        }

        private static void TryDeleteSocket()
        {
            try
            {
                if (File.Exists(SocketPath))
                    File.Delete(SocketPath);
            }
            catch (Exception)
            {
            }
        }
    }
}
