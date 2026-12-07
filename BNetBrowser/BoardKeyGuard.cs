using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace BNetBrowser
{
    // What to do with the normal (physical) keyboard while BNetBrowser is the active window.
    public enum PhysicalKeyboardPolicy
    {
        Allow,        // do not touch the physical keyboard
        BlockDigits   // block 0-9 (top row + numpad) so the keyboard cannot trigger the kiosk
    }

    public sealed class BoardKeyEventArgs : EventArgs
    {
        // '0'..'9', or null when the board sent Enter
        public char? Digit { get; private set; }
        public bool IsEnter { get { return !Digit.HasValue; } }

        // true = the page receives the circled symbols (1-9 -> U+2460.., 0 -> U+24EA) instead of plain digits
        public static bool UseCircledDigits = false;

        // the text that is typed into the page ("" for Enter)
        private string TypedText()
        {
            if (IsEnter) return "";
            char d = Digit.Value;
            if (!UseCircledDigits) return d.ToString();
            return ((char)(d == '0' ? 0x24EA : 0x2460 + (d - '1'))).ToString();
        }

        // JSON string content: non-ASCII characters as \uXXXX
        private static string JsonText(string t)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (char c in t)
            {
                if (c < 128) sb.Append(c);
                else sb.Append("\\u").Append(((int)c).ToString("X4"));
            }
            return sb.ToString();
        }

        public BoardKeyEventArgs(char? digit)
        {
            Digit = digit;
        }

        // Real (trusted) key events for the DevTools protocol: Input.dispatchKeyEvent keyDown + keyUp.
        // The page cannot tell them from typing; digits are inserted natively into the focused input.
        public string[] ToCdpEvents()
        {
            string key, code, text;
            int vk;

            if (IsEnter)
            {
                key = "Enter"; code = "Enter"; text = "\\r"; vk = 13;
            }
            else
            {
                key = Digit.Value.ToString(); code = "Digit" + key; text = JsonText(TypedText()); vk = 48 + (Digit.Value - '0');
            }

            string common = "\"key\":\"" + key + "\",\"code\":\"" + code + "\"," +
                            "\"windowsVirtualKeyCode\":" + vk + ",\"nativeVirtualKeyCode\":" + vk;

            return new string[]
            {
                "{\"type\":\"keyDown\"," + common + ",\"text\":\"" + text + "\",\"unmodifiedText\":\"" + text + "\"}",
                "{\"type\":\"keyUp\"," + common + "}"
            };
        }

        // Builds the JavaScript that replays this key inside the page
        // (keydown -> keypress -> text insert for focused inputs -> keyup).
        public string ToDispatchScript()
        {
            string key, code, text;
            int vk;

            if (IsEnter)
            {
                key = "Enter"; code = "Enter"; text = ""; vk = 13;
            }
            else
            {
                key = Digit.Value.ToString(); text = TypedText(); code = "Digit" + key; vk = 48 + (Digit.Value - '0');
            }

            return DispatchJs + "('" + key + "','" + code + "'," + vk + ",'" + text + "');";
        }

        private const string DispatchJs =
            "(function(key,code,vk,text){" +
            "var t=document.activeElement||document.body;" +
            "var cc=text?text.charCodeAt(0):(key==='Enter'?13:0);" +
            "function mk(type){" +
            "var e=new KeyboardEvent(type,{key:key,code:code,bubbles:true,cancelable:true,composed:true});" +
            "try{Object.defineProperty(e,'keyCode',{get:function(){return vk;}});" +
            "Object.defineProperty(e,'which',{get:function(){return vk;}});" +
            "Object.defineProperty(e,'charCode',{get:function(){return type==='keypress'?cc:0;}});}catch(x){}" +
            "return e;}" +
            "if(t.dispatchEvent(mk('keydown'))){" +
            "if(t.dispatchEvent(mk('keypress'))){" +
            "var tag=(t.tagName||'').toUpperCase();" +
            "if(text&&!t.readOnly&&!t.disabled&&(tag==='TEXTAREA'||(tag==='INPUT'&&/^(text|search|tel|url|password|number|email)$/i.test(t.type||'text')))){" +
            "if(!(t.maxLength>0&&t.value.length>=t.maxLength)){" +
            "var proto=tag==='TEXTAREA'?HTMLTextAreaElement.prototype:HTMLInputElement.prototype;" +
            "Object.getOwnPropertyDescriptor(proto,'value').set.call(t,t.value+text);" +
            "t.dispatchEvent(new Event('input',{bubbles:true}));}" +
            "}else if(key==='Enter'&&tag==='INPUT'&&t.form&&t.form.requestSubmit){t.form.requestSubmit();}" +
            "}}" +
            "t.dispatchEvent(mk('keyup'));})";
    }

    // ------------------------------------------------------------------
    // BoardKeyGuard
    //
    // Windows cannot tell a low-level keyboard hook WHICH keyboard a key came from, and a key
    // that the hook swallows never produces a Raw Input record. So the boards (Pico / Arduino)
    // announce themselves in the key stream with a FRAME:
    //
    //      [Menu key]  digits and Enter ...  [Menu key]
    //       start                             end
    //
    // The Menu key (VK_APPS) is a normal, library-safe key that the boards send as the frame marker.
    // Everything between the two markers is swallowed system-wide (no other app ever sees it)
    // and raised as BoardKeyPressed, which BrowserForm replays inside the page - even when
    // BNetBrowser is minimized or not focused. A frame closes by itself if the end marker never
    // arrives (FrameTimeoutMs without a key).
    //
    // While BNetBrowser is the active window, real digits (top row + numpad) outside a frame are
    // blocked, so the normal keyboard cannot trigger the kiosk.
    //
    // Runs on its own thread, so a busy UI thread can never delay the keyboard of the whole PC.
    // ------------------------------------------------------------------
    public sealed class BoardKeyGuard : IDisposable
    {
        private const uint VK_APPS = 0x5D;          // Menu key = frame marker (toggle)
        private const uint VK_F23 = 0x86;           // F23 = frame start  (harmless if it ever leaks to another app)
        private const uint VK_F24 = 0x87;           // F24 = frame end
        private const int FrameTimeoutMs = 300;     // a frame stays open this long after its last key

        // Remote desktop clients (process names, lower case). Add yours here if it is not listed.
        private static readonly string[] RemoteClients = new string[]
        {
            "bnet.remotedesktop", "mstsc", "msrdc", "msrdcw", "wfica32", "anydesk", "teamviewer", "rustdesk", "parsecd", "vmconnect"
        };
        private const uint RehookCheckMs = 50;      // how often the foreground window is checked
        private const int RehookEveryMs = 100;      // while a remote client stays in front, hook again this often
        private const int ForegroundBurstMs = 3000; // after ANY window change, keep re-hooking for this long
        private const int HealEveryMs = 5000;       // re-hook at least this often (heals a hook Windows silently removed)

        // Raised on the UI thread for each key-down from a board.
        public event EventHandler<BoardKeyEventArgs> BoardKeyPressed;

        // can be changed at any time from the UI thread
        private volatile int policy = (int)PhysicalKeyboardPolicy.BlockDigits;
        public PhysicalKeyboardPolicy PhysicalPolicy
        {
            get { return (PhysicalKeyboardPolicy)policy; }
            set { policy = (int)value; }
        }

        private readonly SynchronizationContext ui;
        private readonly ManualResetEvent ready = new ManualResetEvent(false);
        private Thread thread;
        private uint threadId;
        private Exception startError;
        private IntPtr hook = IntPtr.Zero;
        private LowLevelKeyboardProc hookProc;     // keep a reference so the GC cannot free it
        private IntPtr lastRemoteWindow = IntPtr.Zero;   // remote-client window we last re-hooked for
        private int lastRehookTick;
        private IntPtr winEventHook = IntPtr.Zero;       // tells us the moment the foreground window changes
        private WinEventProc winEventProc;               // keep a reference so the GC cannot free it
        private int lastForegroundChangeTick;
        private bool haveForegroundChange;
        private IntPtr cachedFg = IntPtr.Zero;           // process name cache, so the 50 ms check stays cheap
        private string cachedName;
        private int fgLogged;
        private int logged;

        // ---- diagnostics (see Start): helps find out why a board (e.g. Pico) is not recognised ----
        private bool diag;                 // full key trace, enabled by a "boardguard-debug.txt" file
        private int diagCount;
        private int anomalyCount;
        private int lastMarkerTick;        // when the last F23/F24 arrived
        private string lastMarkerName = "none";
        private int framesStarted, framesEnded;

        // used on the hook thread only
        private bool inFrame;
        private int lastFrameTick;
        private readonly bool[] swallowedDown = new bool[256];   // key-down swallowed -> swallow its key-up too

        private static readonly uint CurrentPid = (uint)Process.GetCurrentProcess().Id;

        // Create this on the UI thread (it remembers it to raise events there).
        public BoardKeyGuard()
        {
            ui = SynchronizationContext.Current;
        }

        // ================= Start / Stop =================

        public void Start()
        {
            if (thread != null) return;

            thread = new Thread(ThreadMain);
            thread.IsBackground = true;                 // never keeps the app alive
            thread.Name = "BoardKeyGuard";
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();

            if (!ready.WaitOne(5000))
                throw new TimeoutException("BoardKeyGuard did not start in time.");

            if (startError != null)
            {
                Exception ex = startError;
                thread = null;
                throw new InvalidOperationException("BoardKeyGuard failed to start: " + ex.Message, ex);
            }

            diag = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "boardguard-debug.txt")) ||
                   File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                            "BNetBrowser", "boardguard-debug.txt"));

            Log("Started. Policy=" + PhysicalPolicy + ". Board frame: [F23] digit/Enter [F24] (or [Menu] ... [Menu])." +
                (diag ? " DIAGNOSTIC TRACE ON." : ""));
        }

        public void Stop()
        {
            Thread t = thread;
            if (t == null) return;
            thread = null;

            PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            t.Join(2000);
            Log("Stopped.");
        }

        public void Dispose()
        {
            Stop();
            ready.Close();
        }

        // ================= Hook thread =================

        private void ThreadMain()
        {
            try
            {
                threadId = GetCurrentThreadId();

                NativeMsg first;
                PeekMessage(out first, IntPtr.Zero, 0, 0, 0);   // creates this thread's message queue

                hookProc = HookCallback;
                using (Process p = Process.GetCurrentProcess())
                using (ProcessModule m = p.MainModule)
                {
                    hook = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc, GetModuleHandle(m.ModuleName), 0);
                }
                if (hook == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to install keyboard hook.");
            }
            catch (Exception ex)
            {
                startError = ex;
                ready.Set();
                return;
            }

            ready.Set();

            // Remote-desktop clients install their own keyboard hook when they get focus. A hook
            // installed later runs BEFORE ours and swallows the board keys, so we re-install ours
            // (on top again) while such a client is the active window. See KeepHookOnTop().
            SetTimer(IntPtr.Zero, IntPtr.Zero, RehookCheckMs, IntPtr.Zero);

            // ...and re-hook the instant the foreground window changes (not only on the timer)
            winEventProc = OnForegroundChanged;
            winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
                                           winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

            NativeMsg msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_TIMER) KeepHookOnTop();
                DispatchMessage(ref msg);
            }

            if (winEventHook != IntPtr.Zero)
            {
                UnhookWinEvent(winEventHook);
                winEventHook = IntPtr.Zero;
            }
            if (hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }
        }

        // ================= Remote desktop support =================

        // Re-installs our hook so it is the first one in the chain again. The new hook is installed
        // before the old one is removed, so no key is ever missed.
        private void KeepHookOnTop()
        {
            RehookNow(false);
        }

        private void OnForegroundChanged(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
                                         int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            RehookNow(true);
        }

        private void RehookNow(bool foregroundJustChanged)
        {
            try
            {
                int now = Environment.TickCount;

                if (foregroundJustChanged)
                {
                    // the newly active app (a remote client, usually) installs ITS keyboard hook a moment
                    // after it gets focus - and that hook would sit in front of ours. So after every
                    // window change we keep putting ours back on top for a few seconds.
                    lastForegroundChangeTick = now;
                    haveForegroundChange = true;
                }

                IntPtr fg = GetForegroundWindow();
                string name;
                if (fg == cachedFg) name = cachedName;
                else
                {
                    name = (fg == IntPtr.Zero) ? null : ForegroundProcessName(fg);
                    cachedFg = fg;
                    cachedName = name;
                }

                bool heal = unchecked(now - lastRehookTick) >= HealEveryMs;
                bool newWindow = false, known = false;

                if (name == null)
                {
                    lastRemoteWindow = IntPtr.Zero;      // nothing, or our own window
                    if (!heal) return;
                }
                else
                {
                    newWindow = foregroundJustChanged || fg != lastRemoteWindow;
                    known = IsRemoteName(name);
                    bool inBurst = haveForegroundChange && unchecked(now - lastForegroundChangeTick) < ForegroundBurstMs;
                    bool due = (known || inBurst) && unchecked(now - lastRehookTick) >= RehookEveryMs;
                    if (!newWindow && !due && !heal) return;
                }

                IntPtr old = hook;
                IntPtr fresh;
                using (Process p = Process.GetCurrentProcess())
                using (ProcessModule m = p.MainModule)
                {
                    fresh = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc, GetModuleHandle(m.ModuleName), 0);
                }
                if (fresh == IntPtr.Zero) return;

                hook = fresh;
                if (old != IntPtr.Zero) UnhookWindowsHookEx(old);

                lastRehookTick = now;
                if (name == null) return;

                lastRemoteWindow = fg;
                if (newWindow && fgLogged < 20)
                {
                    fgLogged++;
                    uint fgPid;
                    GetWindowThreadProcessId(fg, out fgPid);
                    Log("Foreground app: " + name + (known ? " (remote client)" : "") +
                        " [admin: " + ElevationText(ElevationOf(fgPid)) + ", BNetBrowser admin: " + ElevationText(ElevationOf(CurrentPid)) + "]" +
                        " - keyboard hook moved to the top");
                }
            }
            catch { }
        }

        // lower-case process name of the window's owner; null for our own app or when unknown
        private static string ForegroundProcessName(IntPtr hWnd)
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0 || pid == CurrentPid) return null;

                using (Process p = Process.GetProcessById((int)pid))
                    return p.ProcessName.ToLowerInvariant();
            }
            catch { }
            return null;
        }

        // 1 = runs as administrator, 0 = normal, -1 = cannot tell (access denied usually means higher rights)
        private static int ElevationOf(uint pid)
        {
            IntPtr hProc = IntPtr.Zero, hTok = IntPtr.Zero;
            try
            {
                hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) return -1;
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out hTok)) return -1;

                int elevated, len;
                if (!GetTokenInformation(hTok, TokenElevation, out elevated, 4, out len)) return -1;
                return elevated != 0 ? 1 : 0;
            }
            catch { return -1; }
            finally
            {
                if (hTok != IntPtr.Zero) CloseHandle(hTok);
                if (hProc != IntPtr.Zero) CloseHandle(hProc);
            }
        }

        private static string ElevationText(int e)
        {
            return e == 1 ? "yes" : (e == 0 ? "no" : "unknown");
        }

        private static bool IsRemoteName(string name)
        {
            if (name.Contains("remote")) return true;      // any app with "remote" in its name
            foreach (string r in RemoteClients)
                if (name == r) return true;
            return false;
        }

        // ================= Keyboard hook =================

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode == HC_ACTION)
            {
                try
                {
                    // KBDLLHOOKSTRUCT: vkCode at offset 0, flags at offset 8
                    uint vk = (uint)Marshal.ReadInt32(lParam, 0);
                    uint flags = (uint)Marshal.ReadInt32(lParam, 8);

                    if ((flags & LLKHF_INJECTED) == 0 && vk < 256)
                    {
                        bool isUp = (flags & LLKHF_UP) != 0;
                        int now = Environment.TickCount;

                        if (diag && diagCount < 3000)
                        {
                            // full trace: every real key (not only board keys), so the log shows exactly
                            // what Windows receives from the board
                            diagCount++;
                            uint scan = (uint)Marshal.ReadInt32(lParam, 4);
                            Log("KEY vk=0x" + vk.ToString("X2") + " scan=0x" + scan.ToString("X2") +
                                " flags=0x" + flags.ToString("X2") + (isUp ? " UP  " : " DOWN") +
                                " inFrame=" + inFrame + " t=" + now);
                        }

                        // a frame that never got its end marker closes by itself
                        if (inFrame && unchecked(now - lastFrameTick) > FrameTimeoutMs)
                        {
                            inFrame = false;
                            LogFew("Frame timed out");
                        }

                        // ---- frame marker F23 (start) / F24 (end) ----
                        if (vk == VK_F23 || vk == VK_F24)
                        {
                            if (!isUp)
                            {
                                bool start = (vk == VK_F23);
                                // a start while a frame is open = the previous end marker never arrived;
                                // an end with no open frame = the start marker never arrived
                                if (start && inFrame) Anomaly("F23 while a frame was already open (previous F24 lost)");
                                if (!start && !inFrame) Anomaly("F24 without an open frame (F23 lost)");

                                inFrame = start;
                                lastFrameTick = now;
                                lastMarkerTick = now;
                                lastMarkerName = start ? "F23" : "F24";
                                if (start) framesStarted++; else framesEnded++;
                                LogFew(inFrame ? "Frame start" : "Frame end");
                            }
                            return (IntPtr)1;
                        }

                        // ---- frame marker (start / end) ----
                        if (vk == VK_APPS)
                        {
                            if (!isUp)
                            {
                                inFrame = !inFrame;
                                lastFrameTick = now;
                                LogFew(inFrame ? "Frame start" : "Frame end");
                            }
                            return (IntPtr)1;
                        }

                        // ---- key-up of a key whose key-down we swallowed ----
                        if (isUp)
                        {
                            if (swallowedDown[vk])
                            {
                                swallowedDown[vk] = false;
                                return (IntPtr)1;
                            }
                        }
                        else if (inFrame)
                        {
                            // inside a frame: it is the board, no other app may see it
                            lastFrameTick = now;
                            swallowedDown[vk] = true;
                            RaiseBoardKey(vk);
                            return (IntPtr)1;
                        }
                        else if (PhysicalPolicy == PhysicalKeyboardPolicy.BlockDigits && IsDigit(vk) && OurAppIsForeground())
                        {
                            // normal keyboard must not trigger the kiosk
                            swallowedDown[vk] = true;
                            LogFew("Blocked physical digit vk=0x" + vk.ToString("X"));
                            // If a board is attached this is the typical "board key lost its F23 start marker" case
                            Anomaly("Digit 0x" + vk.ToString("X") + " outside a frame was blocked as a physical key (last marker: " +
                                    lastMarkerName + " " + (lastMarkerTick == 0 ? "never" : unchecked(now - lastMarkerTick) + " ms ago") + ")");
                            return (IntPtr)1;
                        }
                    }
                }
                catch { }
            }

            return CallNextHookEx(hook, nCode, wParam, lParam);
        }

        private void RaiseBoardKey(uint vk)
        {
            char? digit;
            if (vk >= 0x30 && vk <= 0x39) digit = (char)('0' + (vk - 0x30));
            else if (vk >= 0x60 && vk <= 0x69) digit = (char)('0' + (vk - 0x60));
            else if (vk == 0x0D) digit = null;        // Enter
            else return;                              // other keys inside a frame: swallowed only

            LogFew("Board key " + (digit.HasValue ? digit.Value.ToString() : "Enter"));

            EventHandler<BoardKeyEventArgs> handler = BoardKeyPressed;
            if (handler == null) return;

            BoardKeyEventArgs args = new BoardKeyEventArgs(digit);

            // never run UI code on the hook thread
            if (ui != null)
                ui.Post(delegate { handler(this, args); }, null);
            else
                ThreadPool.QueueUserWorkItem(delegate { handler(this, args); });
        }

        private static bool IsDigit(uint vKey)
        {
            return (vKey >= 0x30 && vKey <= 0x39) || (vKey >= 0x60 && vKey <= 0x69);
        }

        private static bool OurAppIsForeground()
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;

            uint pid;
            GetWindowThreadProcessId(h, out pid);
            return pid == CurrentPid;
        }

        // Logs unexpected marker sequences (first 100 only, so the log cannot grow without limit)
        private void Anomaly(string message)
        {
            if (anomalyCount >= 100) return;
            anomalyCount++;
            Log("WARN " + message + " [frames started=" + framesStarted + ", ended=" + framesEnded + "]");
        }

        // ================= Log =================
        // %LocalAppData%\BNetBrowser\boardguard.log  (first 40 events only)

        private void LogFew(string message)
        {
            if (logged >= 40) return;
            logged++;
            Log(message);
        }

        // Logging is OFF unless a file named "boardguard-debug.txt" exists next to BNetBrowser.exe
        // (or in %LocalAppData%\BNetBrowser). Delete the file to switch it off again.
        private static bool? logEnabled;

        private static bool LogEnabled()
        {
            if (!logEnabled.HasValue)
            {
                try
                {
                    logEnabled =
                        File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "boardguard-debug.txt")) ||
                        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                                 "BNetBrowser", "boardguard-debug.txt"));
                }
                catch { logEnabled = false; }
            }
            return logEnabled.Value;
        }

        public static void Log(string message)
        {
            //if (!LogEnabled()) return;

            //ThreadPool.QueueUserWorkItem(delegate
            //{
            //    try
            //    {
            //        string dir = Path.Combine(
            //            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BNetBrowser");
            //        Directory.CreateDirectory(dir);
            //        lock (LogLock)
            //            File.AppendAllText(Path.Combine(dir, "boardguard.log"),
            //                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + "\r\n");
            //    }
            //    catch { }
            //});
        }

        private static readonly object LogLock = new object();

        // ================= Win32 interop =================

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const uint WM_QUIT = 0x0012;
        private const uint WM_TIMER = 0x0113;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevation = 20;
        private const int WH_KEYBOARD_LL = 13;
        private const int HC_ACTION = 0;
        private const uint LLKHF_INJECTED = 0x00000010;
        private const uint LLKHF_UP = 0x00000080;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        private delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
                                           int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMsg
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativePoint pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(
            int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref NativeMsg lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("user32.dll")]
        private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}