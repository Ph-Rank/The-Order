using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsWalkthroughSessions
{
    private sealed class GuideSession : IGameGuideLaunchPlan, IDisposable
    {
        private readonly WindowsWalkthroughSessions owner;
        public LaunchSnapshot Snapshot { get; }
        public string GameId => Snapshot.Game.GameId;
        public string Title { get; }
        public string WorkId { get; }
        public long AuthGeneration { get; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        private CancellationTokenSource Cancel { get; }
        public CancellationToken Token { get; }
        private int closed;

        private readonly WindowsGuidePayload payload;
        private readonly WindowsPathPins directories;
        private string Name { get; } = "Local\\TheOrder.Guide." + Guid.NewGuid().ToString("N");
        private MemoryMappedFile Mapping { get; }
        public MemoryMappedViewAccessor View { get; }
        public IReadOnlyDictionary<string, string> Environment { get; }
        private int sequence;
        public int WrittenSequence => sequence;

        public int Pid { get; private set; }
        public long Created { get; private set; }
        private string architecture = "x64";
        public DateTimeOffset AttachedAt { get; private set; }
        public int KeyStatus { get; set; }
        public WindowsGameChat? Chat { get; }
        public bool WasVisible { get; set; }

        // A late request may update the selected guide in the background,
        // but it cannot interrupt a local document or switch the active tab.
        public ImmutableArray<WalkthroughSummary> Guides { get; private set; } = [];
        private string[] guideLabels = [];
        public int Selected { get; set; }
        public long Revision { get; set; }
        public GuideOverlayDocument? NetworkDocument { get; private set; }

        public LocalReadingFiles Local { get; private set; } = new([], []);
        public int Channel { get; set; }
        public int LocalIndex { get; set; }
        public int[] LocalPagePositions { get; } = new int[OverlayChannel.Notes + 1];
        public long ReaderRevision { get; set; }
        public string? ReadingPositionKey { get; set; }

        public LocalDocumentSession Reader { get; }

        public string? Warning { get; set; }
        public string? ReadFailure { get; set; }
        public bool HasDocument => Channel == OverlayChannel.Network
            ? NetworkDocument?.Guide is { Segments.IsEmpty: false }
            : ReadingPositionKey is not null;

        public GuideSession(WindowsWalkthroughSessions owner, LaunchSnapshot snapshot, string title,
            string workId, long generation, LocalReadingFiles files)
        {
            this.owner = owner;
            Reader = owner.CreateDocumentReader();
            Snapshot = snapshot;
            Title = title;
            WorkId = workId;
            AuthGeneration = generation;
            payload = new WindowsGuidePayload(owner.ComponentDirectory);
            try
            {
                Cancel = CancellationTokenSource.CreateLinkedTokenSource(owner.lifetime.Token);
                Token = Cancel.Token;
                Mapping = MemoryMappedFile.CreateNew(Name, GuideOverlayWire.MaximumBytes,
                    MemoryMappedFileAccess.ReadWrite);
                View = Mapping.CreateViewAccessor();
                View.Write(GuideHeader.Magic, GuideOverlayWire.Magic);
                View.Write(GuideHeader.Version, GuideOverlayWire.Version);
                if (owner.ChatFactory is { } factory)
                {
                    Chat = new WindowsGameChat(Name, owner.ChatKey(GameId), title,
                        factory, () => owner.Current(this), Token, owner.ChatFormatter);
                }
                View.Write(GuideHeader.Hotkey, owner.VirtualKey);
                View.Write(GuideHeader.Opacity, .94f);
                View.Write(GuideHeader.FontSize, 22f);
                View.Write(GuideHeader.OwnerPid, System.Environment.ProcessId);
                RefreshLocal(files);
                View.Write(GuideHeader.Graph, 1); // Every new launch starts at the full route map.
                SetAppearance(owner.lightTheme, owner.appearanceDpi);
                View.Write(GuideHeader.HostPulse, System.Environment.TickCount64);
                // Runtime configuration lives in a new session directory, never in a game directory.
                var root = owner.ProfileRoot();
                directories = WindowsPathPins.DirectoryChain(root);
                var sessionRoot = Path.Combine(root, "guide-session-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(sessionRoot);
                WindowsGuidePayload.CheckDirectory(sessionRoot);
                directories.AddDirectory(sessionRoot);
                var addonPath = owner.ComponentDirectory.Replace('\\', '/');
                File.WriteAllText(Path.Combine(sessionRoot, "ReShade.ini"),
                    "[ADDON]\nAddonPath=" + addonPath + "\nDisabledAddons=Generic Depth,Effect Runtime Sync\n" +
                    "[GENERAL]\nNoReloadOnInit=1\nPerformanceMode=1\n" +
                    "[INPUT]\nKeyOverlay=0,0,0,0\nKeyScreenshot=0,0,0,0\n" +
                    "[OVERLAY]\nTutorialProgress=4\nShowClock=0\nShowFPS=0\nShowFrameTime=0\n" +
                    "[STYLE]\nFont=C:/Windows/Fonts/msyh.ttc\nLatinFont=C:/Windows/Fonts/segoeui.ttf\n" +
                    "EditorFont=C:/Windows/Fonts/consola.ttf\nFontSize=20\n", new UTF8Encoding(false));
                Environment = new Dictionary<string, string>
                {
                    ["THE_ORDER_GUIDE_SESSION"] = Name,
                    ["RESHADE_BASE_PATH_OVERRIDE"] = sessionRoot,
                    ["RESHADE_DISABLE_LOADING_CHECK"] = "1",
                    ["RESHADE_DISABLE_LOGGING"] = "1"
                };
                Write(new(title, "正在读取对应攻略…"));
            }
            catch
            {
                Chat?.Dispose();
                View?.Dispose();
                Mapping?.Dispose();
                Cancel?.Dispose();
                payload.Dispose();
                directories?.Dispose();
                throw;
            }
        }

        public void SetAppearance(bool light, int dpi)
        {
            View.Write(GuideHeader.LightTheme, light ? 1 : 0);
            View.Write(GuideHeader.Dpi, dpi);
        }

        private void BindProcess(int pid, long created, bool handoff)
        {
            Pid = pid;
            Created = created;
            AttachedAt = DateTimeOffset.UtcNow;
            View.Write(GuideHeader.Pid, pid);
            View.Write(GuideHeader.Created, created);
            if (handoff)
            {
                KeyStatus = 0;
                View.Write(GuideHeader.RendererPulse, 0L);
                View.Write(GuideHeader.Status, 0);
            }
            Chat?.Bind(pid, created);
            using var process = Process.GetProcessById(pid);
            if (IsWow64Process2(process.Handle, out var machine, out _))
                architecture = machine == 0x14c ? "x86" : "x64";
        }

        public void Attach(int pid, long creationFileTime)
        {
            lock (owner.gate)
            {
                if (owner.disposed || Token.IsCancellationRequested) return;
                BindProcess(pid, creationFileTime, handoff: false);
            }
            var module = Path.Combine(owner.ComponentDirectory, architecture, "TheOrder.GuideRuntime.dll");
            if (WindowsGuidePayload.AllowsNative(Snapshot))
                StartHelper("--inject", module);
            else Warning = "当前启动方式使用窗口助手，请用窗口或无边框全屏。";
            if (StartHelper("--desktop")) owner.ReportReady(this);
        }

        public void AttachObserved(ProcessIdentity identity)
        {
            lock (owner.gate)
            {
                if (owner.disposed || Token.IsCancellationRequested ||
                    (Pid == identity.Pid && Created == identity.CreationFileTime) ||
                    !Alive(identity.Pid, identity.CreationFileTime))
                    return;
                BindProcess(identity.Pid, identity.CreationFileTime, handoff: true);
                if (!StartHelper("--desktop")) return;
                Warning = "当前启动方式使用窗口助手，请用窗口或无边框全屏。";
                owner.ReportReady(this);
            }
        }

        private bool StartHelper(string mode, string? module = null)
        {
            try
            {
                return StartHelperCore(mode, module);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Warning = "攻略显示组件未能启动，请在游戏工具中检查或修复程序安装。";
                owner.Report(GameId, Warning, true);
                return false;
            }
        }

        private bool StartHelperCore(string mode, string? module)
        {
            var binary = Path.Combine(owner.ComponentDirectory, architecture, "TheOrder.GuideHost.exe");
            if (!File.Exists(binary))
            {
                Warning = "攻略显示组件缺失，请修复程序安装。";
                owner.Report(GameId, Warning, true);
                return false;
            }
            var arguments = new List<string>
            {
                mode,
                Pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Created.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Name
            };
            if (module is not null) arguments.Add(module);
            using var helper = WindowsGuideHelperProcess.Start(binary, arguments);
            if (mode == "--inject")
            {
                if (!helper.WaitForExit(8000))
                {
                    // A delayed helper must never edit imports after the game has resumed.
                    try
                    {
                        helper.Kill();
                    }
                    catch (InvalidOperationException) { }
                    helper.WaitForExit();
                    Warning = "全屏攻略准备超时；窗口或无边框模式可尝试攻略快捷键。";
                }
                else if (helper.ExitCode != 0) Warning = "此游戏暂未能启用全屏攻略，可改用窗口或无边框全屏。";
                if (Warning is not null) owner.Report(GameId, Warning, true);
            }
            else if (helper.WaitForExit(150))
            {
                Warning = "攻略显示组件未能连接游戏，可先在网络攻略中阅读。";
                owner.Report(GameId, Warning, true);
                return false;
            }
            return true;
        }

        public void FailedBeforeCreation()
        {
            lock (owner.gate)
            {
                if (owner.IsLatest(this))
                    owner.Report(GameId, "游戏未能启动，助手会话已结束。");
                owner.sessions.Remove(this);
                Dispose();
            }
        }

        public void RefreshLocal(LocalReadingFiles files)
        {
            bool Applies(LocalReadingFile file) => file.InstallationId.Length == 0 ||
                file.InstallationId == Snapshot.Installation.Id;
            Local = new(files.Guides.Where(Applies).ToImmutableArray(), files.Notes.Where(Applies).ToImmutableArray());
            PublishAvailability();
        }

        public void PublishGuides(ImmutableArray<WalkthroughSummary> guides)
        {
            Guides = guides;
            guideLabels = guides.Select(g => g.Source + " · " + g.Language + " · " + g.Release).ToArray();
            PublishAvailability();
        }

        private void PublishAvailability()
        {
            int flags = 0;
            if (!Guides.IsEmpty) flags |= 1;
            if (!Local.Guides.IsEmpty) flags |= 2;
            if (!Local.Notes.IsEmpty) flags |= 4;
            if (Chat is not null) flags |= 8;
            View.Write(GuideHeader.SourceFlags, flags);
        }

        public void Write(GuideOverlayDocument document)
        {
            if (document.Reading is null)
            {
                NetworkDocument = document;
                if (Channel != OverlayChannel.Network) return;
                document = document with
                {
                    Reading = new(OverlayChannel.Network, [], 0, 0, 0, null, HasNetwork: !Guides.IsEmpty,
                        HasGuides: !Local.Guides.IsEmpty, HasNotes: !Local.Notes.IsEmpty)
                };
            }
            ArraySegment<byte> data;
            try
            {
                data = GuideOverlayWire.Encode(document, guideLabels);
            }
            catch (InvalidDataException) when (document.Flow is not null)
            {
                // Optional geometry must not displace a valid body.
                data = GuideOverlayWire.Encode(document with { Flow = null }, guideLabels);
            }

            // The reader accepts a document only between two identical even sequence numbers.
            View.Write(GuideHeader.Sequence, ++sequence);
            Thread.MemoryBarrier();
            View.WriteArray(GuideOverlayWire.HeaderBytes, data.Array!, data.Offset, data.Count);
            View.Write(GuideHeader.Length, data.Count);
            View.Write(GuideHeader.Selected, Selected);
            View.Write(GuideHeader.Channel, Channel);
            Thread.MemoryBarrier();
            View.Write(GuideHeader.Sequence, ++sequence);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            Cancel.Cancel();
            Chat?.Dispose();
            View.Write(GuideHeader.Visible, 0);
            View.Write(GuideHeader.HostPulse, 0L);
            View.Dispose();
            Mapping.Dispose();
            Cancel.Dispose();
            payload.Dispose();
            directories.Dispose();
            lock (owner.gate) owner.Track(Reader.CloseAsync());
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
}
