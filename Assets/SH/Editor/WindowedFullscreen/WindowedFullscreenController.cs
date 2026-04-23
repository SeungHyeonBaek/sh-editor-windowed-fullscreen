#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SH.EditorWindowedFullscreen
{
    /// <summary>
    /// Turns the Unity Editor main window into Windows-style windowed fullscreen.
    /// </summary>
    [InitializeOnLoad]
    internal static class WindowedFullscreenController
    {
        #region Constants

        private const string MENU_ITEM_TOGGLE_FULLSCREEN = "Tools/Windowed Fullscreen/Toggle";
        private const string MENU_ITEM_EXIT_FULLSCREEN = "Tools/Windowed Fullscreen/Exit";
        private const string SHORTCUT_TOGGLE_FULLSCREEN = "SH/Windowed Fullscreen/Toggle";

        private const string SESSION_KEY_IS_FULLSCREEN_ACTIVE = "SH.WindowedFullscreen.IsActive";
        private const string SESSION_KEY_WINDOW_STYLE = "SH.WindowedFullscreen.WindowStyle";
        private const string SESSION_KEY_WINDOW_EX_STYLE = "SH.WindowedFullscreen.WindowExStyle";
        private const string SESSION_KEY_WINDOW_RECT = "SH.WindowedFullscreen.WindowRect";
        private const string SESSION_KEY_WINDOW_WAS_MAXIMIZED = "SH.WindowedFullscreen.WindowWasMaximized";
        private const string SESSION_KEY_GAMEVIEW_MAXIMIZED = "SH.WindowedFullscreen.GameViewMaximized";
        private const string SESSION_KEY_GAMEVIEW_SHOW_TOOLBAR = "SH.WindowedFullscreen.GameViewShowToolbar";

        #endregion

        #region Private Static Fields

        private static readonly Type GameViewType;
        private static readonly PropertyInfo GameViewShowToolbarProperty;
        private static readonly PropertyInfo VisualElementWorldBoundProperty;

        private static EditorWindow _gameViewWindow;
        private static bool _wasEscapePressed;
        private static bool _wasF11Pressed;
        private static IntPtr _mainEditorWindowHandle;
        private static int _unityProcessId;
        private static double _lastToggleTime;
        private static bool _isApplyingFullscreen;
        private static int _fullscreenApplyFramesRemaining;
        private static bool _isNativeFullscreenApplied;

        #endregion

        #region Editor Initialization

        static WindowedFullscreenController()
        {
            GameViewType = typeof(Editor).Assembly.GetType("UnityEditor.GameView");
            GameViewShowToolbarProperty = GameViewType?.GetProperty(
                "showToolbar",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            VisualElementWorldBoundProperty = typeof(UnityEngine.UIElements.VisualElement).GetProperty(
                "worldBound",
                BindingFlags.Instance | BindingFlags.Public);

            _unityProcessId = Process.GetCurrentProcess().Id;

            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.update += UpdateFullscreenState;
            EditorApplication.delayCall += RecoverMainWindowIfNeeded;
        }

        #endregion

        #region Menu

        [MenuItem(MENU_ITEM_TOGGLE_FULLSCREEN)]
        private static void ToggleFullscreenMenu()
        {
            TryToggleFullscreen();
        }

        [MenuItem(MENU_ITEM_TOGGLE_FULLSCREEN, true)]
        private static bool ValidateToggleFullscreenMenu()
        {
            return !EditorApplication.isCompiling;
        }

        [MenuItem(MENU_ITEM_EXIT_FULLSCREEN)]
        private static void ExitFullscreenMenu()
        {
            ExitFullscreen();
        }

        [MenuItem(MENU_ITEM_EXIT_FULLSCREEN, true)]
        private static bool ValidateExitFullscreenMenu()
        {
            return IsFullscreenActive();
        }

        [Shortcut(SHORTCUT_TOGGLE_FULLSCREEN, KeyCode.F11)]
        private static void ToggleFullscreenShortcut()
        {
            if (EditorApplication.isCompiling)
            {
                return;
            }

            TryToggleFullscreen();
        }

        #endregion

        #region Core Logic

        private static bool TryToggleFullscreen()
        {
            if (EditorApplication.isCompiling)
            {
                return false;
            }

            double currentTime = EditorApplication.timeSinceStartup;
            if (currentTime - _lastToggleTime < 0.35d)
            {
                return false;
            }

            _lastToggleTime = currentTime;
            ToggleFullscreen();
            return true;
        }

        private static void ToggleFullscreen()
        {
            if (IsFullscreenActive())
            {
                ExitFullscreen();
            }
            else
            {
                EnterFullscreen();
            }
        }

        private static void EnterFullscreen()
        {
#if !UNITY_EDITOR_WIN
            UnityEngine.Debug.LogError("[WindowedFullscreenController] This feature is only supported on the Windows Editor.");
            return;
#else
            if (GameViewType == null)
            {
                UnityEngine.Debug.LogError("[WindowedFullscreenController] Could not find the UnityEditor.GameView type.");
                return;
            }

            CacheMainEditorWindowHandle();
            if (_mainEditorWindowHandle == IntPtr.Zero)
            {
                UnityEngine.Debug.LogError("[WindowedFullscreenController] Could not resolve the Unity Editor main window handle.");
                return;
            }

            EditorWindow gameViewWindow = GetOrCreateGameViewWindow();
            if (gameViewWindow == null)
            {
                UnityEngine.Debug.LogError("[WindowedFullscreenController] Could not open the GameView window.");
                return;
            }

            _gameViewWindow = gameViewWindow;
            CacheMainWindowState();
            SessionState.SetBool(SESSION_KEY_GAMEVIEW_MAXIMIZED, _gameViewWindow.maximized);

            _gameViewWindow.maximized = true;
            ApplyGameViewToolbarVisibility(showToolbar: false);
            FocusGameView();

            SessionState.SetBool(SESSION_KEY_IS_FULLSCREEN_ACTIVE, true);
            _wasEscapePressed = false;
            _wasF11Pressed = false;
            _isApplyingFullscreen = true;
            _fullscreenApplyFramesRemaining = 8;
            _isNativeFullscreenApplied = false;
#endif
        }

        private static void ExitFullscreen()
        {
            _isApplyingFullscreen = false;
            _fullscreenApplyFramesRemaining = 0;

#if UNITY_EDITOR_WIN
            if (_isNativeFullscreenApplied)
            {
                RestoreMainEditorWindowState(bringToFront: true);
            }
#endif

            _isNativeFullscreenApplied = false;
            RestoreGameViewState();
            ClearFullscreenSession();
        }

        #endregion

        #region Editor Events

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            switch (state)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    if (IsFullscreenActive())
                    {
                        EditorApplication.delayCall += FocusGameView;
                        _isApplyingFullscreen = true;
                        _fullscreenApplyFramesRemaining = 8;
                    }
                    break;

                case PlayModeStateChange.ExitingPlayMode:
                    if (IsFullscreenActive())
                    {
                        ExitFullscreen();
                    }
                    break;
            }
        }

        private static void UpdateFullscreenState()
        {
#if UNITY_EDITOR_WIN
            bool isUnityForeground = IsUnityProcessForeground();
            bool isF11Pressed = IsF11Pressed();
#else
            bool isUnityForeground = false;
            bool isF11Pressed = false;
#endif

        bool shouldToggleFullscreen = isF11Pressed && !_wasF11Pressed && isUnityForeground;
        _wasF11Pressed = isF11Pressed;

        if (shouldToggleFullscreen)
        {
            TryToggleFullscreen();
            return;
        }

            if (!IsFullscreenActive())
            {
                _wasEscapePressed = false;
                return;
            }

#if UNITY_EDITOR_WIN
            if (!isUnityForeground)
            {
                if (_isNativeFullscreenApplied)
                {
                    RestoreMainEditorWindowState(bringToFront: false);
                    _isNativeFullscreenApplied = false;
                }

                _isApplyingFullscreen = true;
                _fullscreenApplyFramesRemaining = 8;
            }
            else if (_isApplyingFullscreen || _fullscreenApplyFramesRemaining > 0 || !_isNativeFullscreenApplied)
            {
                ApplyMainEditorWindowFullscreen();
                _isNativeFullscreenApplied = true;

                if (_fullscreenApplyFramesRemaining > 0)
                {
                    _fullscreenApplyFramesRemaining--;
                }

                if (_fullscreenApplyFramesRemaining <= 0)
                {
                    _isApplyingFullscreen = false;
                }
            }
#endif

            bool isEscapePressed = IsEscapePressed();
            bool shouldExitFullscreen = isEscapePressed && !_wasEscapePressed;
            _wasEscapePressed = isEscapePressed;

            if (shouldExitFullscreen)
            {
                ExitFullscreen();
            }
        }

        private static void RecoverMainWindowIfNeeded()
        {
            if (!IsFullscreenActive())
            {
                return;
            }

#if UNITY_EDITOR_WIN
            RestoreMainEditorWindowState(bringToFront: false);
#endif
            _isNativeFullscreenApplied = false;
            RestoreGameViewState();
            ClearFullscreenSession();
        }

        #endregion

        #region Helper Methods

        private static bool IsFullscreenActive()
        {
            return SessionState.GetBool(SESSION_KEY_IS_FULLSCREEN_ACTIVE, false);
        }

        private static EditorWindow GetOrCreateGameViewWindow()
        {
            EditorWindow existingGameView = FindGameViewWindow();
            if (existingGameView != null)
            {
                return existingGameView;
            }

            return EditorWindow.GetWindow(GameViewType);
        }

        private static EditorWindow FindGameViewWindow()
        {
            if (GameViewType == null)
            {
                return null;
            }

            Object[] gameViewWindows = Resources.FindObjectsOfTypeAll(GameViewType);
            for (int i = 0; i < gameViewWindows.Length; i++)
            {
                if (gameViewWindows[i] is EditorWindow editorWindow)
                {
                    return editorWindow;
                }
            }

            return null;
        }

        private static void FocusGameView()
        {
            _gameViewWindow ??= GetOrCreateGameViewWindow();
            if (_gameViewWindow == null)
            {
                return;
            }

            _gameViewWindow.Focus();
            _gameViewWindow.Repaint();
        }

        private static void RestoreGameViewState()
        {
            EditorWindow gameViewWindow = _gameViewWindow ?? FindGameViewWindow();
            if (gameViewWindow == null)
            {
                _gameViewWindow = null;
                return;
            }

            bool wasMaximized = SessionState.GetBool(SESSION_KEY_GAMEVIEW_MAXIMIZED, false);
            bool wasToolbarVisible = SessionState.GetBool(SESSION_KEY_GAMEVIEW_SHOW_TOOLBAR, true);
            ApplyGameViewToolbarVisibility(wasToolbarVisible);
            gameViewWindow.maximized = wasMaximized;
            _gameViewWindow = null;
        }

        private static void ClearFullscreenSession()
        {
            SessionState.SetBool(SESSION_KEY_IS_FULLSCREEN_ACTIVE, false);
            SessionState.EraseString(SESSION_KEY_WINDOW_STYLE);
            SessionState.EraseString(SESSION_KEY_WINDOW_EX_STYLE);
            SessionState.EraseString(SESSION_KEY_WINDOW_RECT);
            SessionState.EraseBool(SESSION_KEY_WINDOW_WAS_MAXIMIZED);
            SessionState.EraseBool(SESSION_KEY_GAMEVIEW_MAXIMIZED);
            SessionState.EraseBool(SESSION_KEY_GAMEVIEW_SHOW_TOOLBAR);

            _wasEscapePressed = false;
            _wasF11Pressed = false;
            _lastToggleTime = 0d;
            _fullscreenApplyFramesRemaining = 0;
            _isNativeFullscreenApplied = false;
        }

        private static bool IsEscapePressed()
        {
#if UNITY_EDITOR_WIN
            return (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
#else
            return false;
#endif
        }

        private static bool IsF11Pressed()
        {
#if UNITY_EDITOR_WIN
            return (GetAsyncKeyState(VK_F11) & 0x8000) != 0;
#else
            return false;
#endif
        }

        private static bool TryParseSessionLong(string key, out long value)
        {
            string rawValue = SessionState.GetString(key, string.Empty);
            return long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static void ApplyGameViewToolbarVisibility(bool showToolbar)
        {
            if (GameViewShowToolbarProperty == null)
            {
                return;
            }

            _gameViewWindow ??= GetOrCreateGameViewWindow();
            if (_gameViewWindow == null)
            {
                return;
            }

            try
            {
                if (!SessionState.GetBool(SESSION_KEY_IS_FULLSCREEN_ACTIVE, false))
                {
                    bool currentToolbarState = (bool)GameViewShowToolbarProperty.GetValue(_gameViewWindow);
                    SessionState.SetBool(SESSION_KEY_GAMEVIEW_SHOW_TOOLBAR, currentToolbarState);
                }

                GameViewShowToolbarProperty.SetValue(_gameViewWindow, showToolbar);
                _gameViewWindow.Repaint();
            }
            catch
            {
                // Unity 내부 API가 버전별로 다를 수 있어 실패 시 조용히 폴백합니다.
            }
        }

        #endregion

        #region Windows Native

#if UNITY_EDITOR_WIN
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const uint GA_ROOT = 2;

        private const long WS_POPUP = unchecked((long)0x80000000);
        private const long WS_VISIBLE = 0x10000000L;
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_MINIMIZEBOX = 0x00020000L;
        private const long WS_MAXIMIZEBOX = 0x00010000L;
        private const long WS_SYSMENU = 0x00080000L;

        private const long WS_EX_DLGMODALFRAME = 0x00000001L;
        private const long WS_EX_CLIENTEDGE = 0x00000200L;
        private const long WS_EX_STATICEDGE = 0x00020000L;
        private const long WS_EX_WINDOWEDGE = 0x00000100L;

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const int SW_MAXIMIZE = 3;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_RESTORE = 9;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_F11 = 0x7A;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public POINT ptMinPosition;
            public POINT ptMaxPosition;
            public RECT rcNormalPosition;
        }

        private static void CacheMainEditorWindowHandle()
        {
            if (_mainEditorWindowHandle != IntPtr.Zero)
            {
                return;
            }

            Process currentProcess = Process.GetCurrentProcess();
            IntPtr processMainWindow = currentProcess.MainWindowHandle;
            if (processMainWindow != IntPtr.Zero)
            {
                IntPtr rootWindow = GetRootWindow(processMainWindow);
                if (rootWindow != IntPtr.Zero)
                {
                    _mainEditorWindowHandle = rootWindow;
                    return;
                }
            }

            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow != IntPtr.Zero)
            {
                _mainEditorWindowHandle = GetRootWindow(foregroundWindow);
            }
        }

        private static IntPtr GetRootWindow(IntPtr windowHandle)
        {
            if (windowHandle == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            IntPtr rootWindow = GetAncestor(windowHandle, GA_ROOT);
            return rootWindow != IntPtr.Zero ? rootWindow : windowHandle;
        }

        private static void CacheMainWindowState()
        {
            CacheMainEditorWindowHandle();
            if (_mainEditorWindowHandle == IntPtr.Zero)
            {
                return;
            }

            long windowStyle = GetWindowLongPtr(_mainEditorWindowHandle, GWL_STYLE).ToInt64();
            long windowExStyle = GetWindowLongPtr(_mainEditorWindowHandle, GWL_EXSTYLE).ToInt64();

            SessionState.SetString(SESSION_KEY_WINDOW_STYLE, windowStyle.ToString(CultureInfo.InvariantCulture));
            SessionState.SetString(SESSION_KEY_WINDOW_EX_STYLE, windowExStyle.ToString(CultureInfo.InvariantCulture));

            if (GetWindowRect(_mainEditorWindowHandle, out RECT currentWindowRect))
            {
                SessionState.SetString(
                    SESSION_KEY_WINDOW_RECT,
                    string.Join("|",
                        currentWindowRect.Left,
                        currentWindowRect.Top,
                        currentWindowRect.Right,
                        currentWindowRect.Bottom));
            }

            SessionState.SetBool(SESSION_KEY_WINDOW_WAS_MAXIMIZED, IsZoomed(_mainEditorWindowHandle));
        }

        private static void ApplyMainEditorWindowFullscreen()
        {
            CacheMainEditorWindowHandle();
            if (_mainEditorWindowHandle == IntPtr.Zero)
            {
                return;
            }

            long windowStyle = GetWindowLongPtr(_mainEditorWindowHandle, GWL_STYLE).ToInt64();
            long windowExStyle = GetWindowLongPtr(_mainEditorWindowHandle, GWL_EXSTYLE).ToInt64();

            windowStyle &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
            windowStyle |= WS_POPUP | WS_VISIBLE;
            windowExStyle &= ~(WS_EX_DLGMODALFRAME | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE | WS_EX_WINDOWEDGE);

            SetWindowLongPtr(_mainEditorWindowHandle, GWL_STYLE, new IntPtr(windowStyle));
            SetWindowLongPtr(_mainEditorWindowHandle, GWL_EXSTYLE, new IntPtr(windowExStyle));

            Rect monitorRect = GetMonitorRect(_mainEditorWindowHandle);
            Vector4 gameViewInsets = GetGameViewInsets();
            SetWindowPos(
                _mainEditorWindowHandle,
                IntPtr.Zero,
                Mathf.RoundToInt(monitorRect.x - gameViewInsets.x),
                Mathf.RoundToInt(monitorRect.y - gameViewInsets.y),
                Mathf.RoundToInt(monitorRect.width + gameViewInsets.x + gameViewInsets.z),
                Mathf.RoundToInt(monitorRect.height + gameViewInsets.y + gameViewInsets.w),
                SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);

            SetForegroundWindow(_mainEditorWindowHandle);
        }

        private static void RestoreMainEditorWindowState(bool bringToFront)
        {
            CacheMainEditorWindowHandle();
            if (_mainEditorWindowHandle == IntPtr.Zero)
            {
                return;
            }

            if (TryParseSessionLong(SESSION_KEY_WINDOW_STYLE, out long windowStyle))
            {
                SetWindowLongPtr(_mainEditorWindowHandle, GWL_STYLE, new IntPtr(windowStyle));
            }

            if (TryParseSessionLong(SESSION_KEY_WINDOW_EX_STYLE, out long windowExStyle))
            {
                SetWindowLongPtr(_mainEditorWindowHandle, GWL_EXSTYLE, new IntPtr(windowExStyle));
            }

            string rectRaw = SessionState.GetString(SESSION_KEY_WINDOW_RECT, string.Empty);
            string[] rectValues = rectRaw.Split('|', StringSplitOptions.RemoveEmptyEntries);
            if (rectValues.Length == 4)
            {
                int left = int.Parse(rectValues[0], CultureInfo.InvariantCulture);
                int top = int.Parse(rectValues[1], CultureInfo.InvariantCulture);
                int right = int.Parse(rectValues[2], CultureInfo.InvariantCulture);
                int bottom = int.Parse(rectValues[3], CultureInfo.InvariantCulture);

                SetWindowPos(
                    _mainEditorWindowHandle,
                    IntPtr.Zero,
                    left,
                    top,
                    right - left,
                    bottom - top,
                    SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
            }

            bool wasMaximized = SessionState.GetBool(SESSION_KEY_WINDOW_WAS_MAXIMIZED, false);
            ShowWindow(
                _mainEditorWindowHandle,
                wasMaximized ? SW_MAXIMIZE : (bringToFront ? SW_RESTORE : SW_SHOWNOACTIVATE));

            SetWindowPos(
                _mainEditorWindowHandle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE);

            if (bringToFront)
            {
                SetForegroundWindow(_mainEditorWindowHandle);
            }
        }

        private static bool IsUnityProcessForeground()
        {
            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero)
            {
                return false;
            }

            _ = GetWindowThreadProcessId(foregroundWindow, out uint processId);
            return processId != 0 && processId == (uint)_unityProcessId;
        }

        private static Rect GetMonitorRect(IntPtr windowHandle)
        {
            IntPtr monitorHandle = MonitorFromWindow(windowHandle, MONITOR_DEFAULTTONEAREST);
            if (monitorHandle == IntPtr.Zero)
            {
                Resolution currentResolution = Screen.currentResolution;
                return new Rect(0f, 0f, currentResolution.width, currentResolution.height);
            }

            MONITORINFO monitorInfo = new MONITORINFO
            {
                cbSize = Marshal.SizeOf<MONITORINFO>()
            };

            if (!GetMonitorInfo(monitorHandle, ref monitorInfo))
            {
                Resolution currentResolution = Screen.currentResolution;
                return new Rect(0f, 0f, currentResolution.width, currentResolution.height);
            }

            return new Rect(
                monitorInfo.rcMonitor.Left,
                monitorInfo.rcMonitor.Top,
                monitorInfo.rcMonitor.Right - monitorInfo.rcMonitor.Left,
                monitorInfo.rcMonitor.Bottom - monitorInfo.rcMonitor.Top);
        }

        private static Vector4 GetGameViewInsets()
        {
            _gameViewWindow ??= GetOrCreateGameViewWindow();
            if (_gameViewWindow == null || _mainEditorWindowHandle == IntPtr.Zero)
            {
                return Vector4.zero;
            }

            if (!GetWindowRect(_mainEditorWindowHandle, out RECT mainWindowRect))
            {
                return Vector4.zero;
            }

            Rect gameViewRect = GetGameViewContentRect();
            float leftInset = Mathf.Max(0f, gameViewRect.xMin - mainWindowRect.Left);
            float topInset = Mathf.Max(0f, gameViewRect.yMin - mainWindowRect.Top);
            float rightInset = Mathf.Max(0f, mainWindowRect.Right - gameViewRect.xMax);
            float bottomInset = Mathf.Max(0f, mainWindowRect.Bottom - gameViewRect.yMax);

            return new Vector4(leftInset, topInset, rightInset, bottomInset);
        }

        private static Rect GetGameViewContentRect()
        {
            if (_gameViewWindow == null)
            {
                return default;
            }

            float pixelsPerPoint = GetGameViewPixelsPerPoint();
            Rect gameViewRect = ConvertPointsRectToPixels(_gameViewWindow.position, pixelsPerPoint);
            if (VisualElementWorldBoundProperty == null || _gameViewWindow.rootVisualElement == null)
            {
                return gameViewRect;
            }

            try
            {
                object worldBoundObject = VisualElementWorldBoundProperty.GetValue(_gameViewWindow.rootVisualElement);
                if (worldBoundObject is Rect worldBound && worldBound.width > 0f && worldBound.height > 0f)
                {
                    Rect worldBoundPixels = ConvertPointsRectToPixels(worldBound, pixelsPerPoint);
                    return new Rect(
                        gameViewRect.x + worldBoundPixels.xMin,
                        gameViewRect.y + worldBoundPixels.yMin,
                        worldBoundPixels.width,
                        worldBoundPixels.height);
                }
            }
            catch
            {
                // Unity 버전 차이로 실패하면 기존 window rect 기반으로 폴백합니다.
            }

            return gameViewRect;
        }

        private static float GetGameViewPixelsPerPoint()
        {
            if (_gameViewWindow?.rootVisualElement != null && _gameViewWindow.rootVisualElement.panel != null)
            {
                float scaledPixelsPerPoint = _gameViewWindow.rootVisualElement.scaledPixelsPerPoint;
                if (scaledPixelsPerPoint > 0f)
                {
                    return scaledPixelsPerPoint;
                }
            }

            float editorPixelsPerPoint = EditorGUIUtility.pixelsPerPoint;
            return editorPixelsPerPoint > 0f ? editorPixelsPerPoint : 1f;
        }

        private static Rect ConvertPointsRectToPixels(Rect pointRect, float pixelsPerPoint)
        {
            if (pixelsPerPoint <= 0f || Mathf.Approximately(pixelsPerPoint, 1f))
            {
                return pointRect;
            }

            return new Rect(
                pointRect.x * pixelsPerPoint,
                pointRect.y * pixelsPerPoint,
                pointRect.width * pixelsPerPoint,
                pointRect.height * pixelsPerPoint);
        }
#endif

        #endregion
    }
}
#endif
