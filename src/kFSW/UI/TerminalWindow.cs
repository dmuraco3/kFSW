using System;
using System.Collections.Generic;
using System.IO;
using kFSW.Config;
using kFSW.Core;
using kFSW.Executive;
using kFSW.Parts;
using UnityEngine;

namespace kFSW.UI
{
    /// <summary>
    /// Unified collapsible IMGUI flight computer terminal and compact status strip.
    /// Features an opaque dark skin, zero-control-ID log rendering (preventing focus loss as logs stream),
    /// strict single-fire KeyDown handling (preventing duplicate Tab/Enter), and hover + keyboard
    /// <see cref="InputLockManager"/> guards so typing never stages and scrolling never zooms the camera.
    /// </summary>
    public sealed class TerminalWindow : IDisposable
    {
        private const ControlTypes KeyboardLockMask =
            ControlTypes.ALL_SHIP_CONTROLS |
            ControlTypes.STAGING |
            ControlTypes.ACTIONS_ALL |
            ControlTypes.TIMEWARP |
            ControlTypes.VESSEL_SWITCHING |
            ControlTypes.MAP_TOGGLE |
            ControlTypes.CAMERACONTROLS |
            ControlTypes.QUICKSAVE |
            ControlTypes.QUICKLOAD;

        private const ControlTypes HoverScrollLockMask = ControlTypes.CAMERACONTROLS;

        private const float ExpandedWidth = 760f;
        private const float ExpandedHeight = 440f;
        private const float StripWidth = 560f;
        private const float StripHeight = 58f;
        private const float ScrollbarReserve = 20f;

        private static readonly Color ColorTrace = new Color(0.60f, 0.64f, 0.70f);
        private static readonly Color ColorDebug = new Color(0.78f, 0.82f, 0.88f);
        private static readonly Color ColorInfo = new Color(0.94f, 0.96f, 0.98f);
        private static readonly Color ColorWarn = new Color(1.00f, 0.84f, 0.30f);
        private static readonly Color ColorError = new Color(1.00f, 0.38f, 0.36f);
        private static readonly Color ColorHost = new Color(0.38f, 0.90f, 0.96f);
        private static readonly Color ColorResume = new Color(0.34f, 0.96f, 0.58f);

        private readonly KFSWExecutive _executive;
        private readonly int _windowId;
        private readonly string _inputControlName;
        private readonly string _archiveControlName;
        private readonly string _keyboardLockId;
        private readonly string _hoverLockId;
        private readonly CommandHistory _history = new CommandHistory(64);
        private readonly GUIContent _reusableLineContent = new GUIContent();
        private readonly GUIContent _windowTitleContent = new GUIContent("kFSW Terminal");
        private readonly GUIContent _stripTitleContent = new GUIContent(string.Empty);
        private readonly GUI.WindowFunction _windowFunc;

        private ModuleKFSWCore? _activeCore;
        private Rect _expandedRect;
        private Rect _stripRect;
        private bool _rectsInitialized;
        private bool _isVisible;
        private bool _collapsed;
        private bool _keyboardLockActive;
        private bool _hoverLockActive;
        private bool _showArchiveBar;
        private bool _focusCommandNextDraw;
        private bool _moveCaretToEnd;
        private bool _autoScroll = true;
        private bool _pendingScrollToBottom;
        private bool _justCleared;
        private bool _suppressInputLockThisFrame;

        private string _commandInput = string.Empty;
        private string _archiveEditText = string.Empty;
        private Vector2 _scrollPos;

        // Cached formatted log snapshot and line heights (drawn via GUIStyle.Draw to allocate zero control IDs).
        private LogEntry[] _entrySnapshot = new LogEntry[512];
        private string[] _formattedLines = new string[512];
        private LogLevel[] _formattedLevels = new LogLevel[512];
        private float[] _lineHeights = new float[512];
        private float _totalLogHeight;
        private float _lastMeasureWidth = -1f;
        private int _formattedCount;
        private uint _lastLogVersion;
        private int _lastLogCount = -1;
        private uint _lastFormattedSeq;
        private ModuleKFSWCore? _lastLogCore;

        // Cached header/status strings to minimize OnGUI allocations.
        private ModuleKFSWCore? _cachedMetaCore;
        private VmState _cachedState;
        private int _cachedHardwareTier;
        private string _cachedDisplayName = string.Empty;
        private string _cachedProgramPath = string.Empty;
        private string _cachedProgramName = "<none>";
        private string _cachedStateText = "IDLE";
        private string _cachedStatusLine = string.Empty;
        private string _cachedLastError = string.Empty;
        private ulong _cachedLastFuel;
        private ulong _cachedPeakFuel;
        private ulong _cachedFuelBudget;
        private float _cachedFuelRatio;
        private float _cachedPeakRatio;
        private string _cachedFuelText = "0%";
        private bool _cachedAuthority;
        private string _cachedHeaderLabel = "<no CPU>";
        private string _cachedStatusBar = string.Empty;
        private string _cachedDisplayStatus = string.Empty;

        // Cached styles and textures (all destroyed in Dispose).
        private bool _stylesInitialized;
        private Font? _monoFont;
        private Texture2D? _windowBgTex;
        private Texture2D? _stripBgTex;
        private Texture2D? _logBgTex;
        private Texture2D? _inputBgTex;
        private Texture2D? _btnBgTex;
        private Texture2D? _btnHoverTex;
        private Texture2D? _trackTex;
        private Texture2D? _fillGreenTex;
        private Texture2D? _fillAmberTex;
        private Texture2D? _fillRedTex;
        private Texture2D? _peakTex;

        private GUIStyle? _windowStyle;
        private GUIStyle? _stripWindowStyle;
        private GUIStyle? _logBoxStyle;
        private GUIStyle? _monoStyle;
        private GUIStyle? _inputStyle;
        private GUIStyle? _btnStyle;
        private GUIStyle? _activeBtnStyle;
        private GUIStyle? _resumeBtnStyle;
        private GUIStyle? _abortBtnStyle;
        private GUIStyle? _badgeStyle;
        private GUIStyle? _subBarStyle;
        private GUIStyle? _stripLabelStyle;
        private GUIStyle? _promptStyle;

        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible == value)
                {
                    return;
                }

                _isVisible = value;
                if (!_isVisible)
                {
                    ClearInputLock(force: true);
                }
                else if (!_collapsed)
                {
                    _focusCommandNextDraw = true;
                }
            }
        }

        public bool IsCollapsed
        {
            get => _collapsed;
            set
            {
                if (_collapsed == value)
                {
                    return;
                }

                _collapsed = value;
                ArchiveSettings.TerminalCollapsed = _collapsed;
                if (_collapsed)
                {
                    if (IsTextInputFocused())
                    {
                        GUI.FocusControl(null);
                    }

                    ClearKeyboardLock(force: true);
                }
                else if (_isVisible)
                {
                    _focusCommandNextDraw = true;
                    JumpToBottom();
                }
            }
        }

        public Rect WindowRect => _collapsed ? _stripRect : _expandedRect;

        public TerminalWindow(KFSWExecutive executive)
        {
            _executive = executive ?? throw new ArgumentNullException(nameof(executive));
            _windowId = KFSWWindowIds.Allocate();
            _inputControlName = "kFSW_CmdInput_" + _windowId;
            _archiveControlName = "kFSW_ArcInput_" + _windowId;
            _keyboardLockId = "kFSW_Terminal_" + _windowId;
            _hoverLockId = "kFSW_Hover_" + _windowId;
            _windowFunc = DrawWindowContents;
        }

        public void RestoreState(bool visible, bool collapsed)
        {
            _isVisible = visible;
            _collapsed = collapsed;
            if (!visible)
            {
                ClearInputLock(force: true);
            }
        }

        public void Draw(bool uiHidden, ModuleKFSWCore? core, bool suppressInputLock = false)
        {
            _suppressInputLockThisFrame = uiHidden || suppressInputLock;
            if (!_isVisible || uiHidden || suppressInputLock)
            {
                ClearInputLock();
                return;
            }

            EnsureInitialized();

            if (_collapsed)
            {
                ClampRect(ref _stripRect, StripHeight);
            }
            else
            {
                ClampRect(ref _expandedRect, ExpandedHeight);
            }

            Event ev = Event.current;
            Rect activeRect = WindowRect;

            if (!_collapsed && ev != null && ev.type == EventType.MouseDown && !activeRect.Contains(ev.mousePosition))
            {
                if (IsTextInputFocused())
                {
                    GUI.FocusControl(null);
                    ClearKeyboardLock();
                }
            }

            _activeCore = core;
            if (_collapsed)
            {
                _stripRect.width = StripWidth;
                _stripRect = GUILayout.Window(
                    _windowId,
                    _stripRect,
                    _windowFunc,
                    _stripTitleContent,
                    _stripWindowStyle!,
                    GUILayout.Width(StripWidth),
                    GUILayout.MaxWidth(StripWidth));
                ClearKeyboardLock();
            }
            else
            {
                _expandedRect.width = ExpandedWidth;
                _expandedRect.height = ExpandedHeight;
                _expandedRect = GUILayout.Window(
                    _windowId,
                    _expandedRect,
                    _windowFunc,
                    _windowTitleContent,
                    _windowStyle!,
                    GUILayout.Width(ExpandedWidth),
                    GUILayout.MaxWidth(ExpandedWidth),
                    GUILayout.Height(ExpandedHeight),
                    GUILayout.MaxHeight(ExpandedHeight));
                UpdateKeyboardLock(uiHidden, suppressInputLock);
            }

            UpdateHoverScrollLock(uiHidden, suppressInputLock, WindowRect, ev);
        }

        public void ClearLog(ModuleKFSWCore core)
        {
            core.LogBuffer.Clear();
            if (_formattedCount > 0)
            {
                Array.Clear(_formattedLines, 0, _formattedCount);
            }

            _formattedCount = 0;
            _totalLogHeight = 0f;
            _lastLogCount = 0;
            _lastFormattedSeq = 0u;
            _lastLogVersion = core.LogBuffer.Version;
            _lastLogCore = core;
            _justCleared = true;
            JumpToBottom();
        }

        public void ClearInputLock(bool force = false)
        {
            ClearKeyboardLock(force);
            ClearHoverLock(force);
        }

        public void Dispose()
        {
            ClearInputLock(force: true);
            if (_monoFont != null)
            {
                UnityEngine.Object.Destroy(_monoFont);
                _monoFont = null;
            }

            DestroyTex(ref _windowBgTex);
            DestroyTex(ref _stripBgTex);
            DestroyTex(ref _logBgTex);
            DestroyTex(ref _inputBgTex);
            DestroyTex(ref _btnBgTex);
            DestroyTex(ref _btnHoverTex);
            DestroyTex(ref _trackTex);
            DestroyTex(ref _fillGreenTex);
            DestroyTex(ref _fillAmberTex);
            DestroyTex(ref _fillRedTex);
            DestroyTex(ref _peakTex);
        }

        private void ClearKeyboardLock(bool force = false)
        {
            if (_keyboardLockActive || force)
            {
                _keyboardLockActive = false;
                InputLockManager.RemoveControlLock(_keyboardLockId);
            }
        }

        private void ClearHoverLock(bool force = false)
        {
            if (_hoverLockActive || force)
            {
                _hoverLockActive = false;
                InputLockManager.RemoveControlLock(_hoverLockId);
            }
        }

        private void DrawWindowContents(int windowId)
        {
            ModuleKFSWCore? core = _activeCore;
            RefreshMetaCache(core);

            if (_collapsed)
            {
                DrawCollapsedStrip(core);
                GUI.DragWindow(new Rect(0f, 0f, 10000f, 100f));
                return;
            }

            DrawHeaderBar(core);

            if (core != null)
            {
                DrawStatusSubBar(core);
            }

            if (_showArchiveBar)
            {
                DrawArchiveBar(core);
            }

            DrawLogArea(core);

            if (core != null)
            {
                DrawInputBar(core);
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        private void DrawCollapsedStrip(ModuleKFSWCore? core)
        {
            if (core == null)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("EXPAND", _btnStyle!, GUILayout.Width(58f)))
                {
                    IsCollapsed = false;
                }

                Color prev = GUI.contentColor;
                if (!string.IsNullOrEmpty(_executive.EngineLoadError))
                {
                    GUI.contentColor = ColorError;
                    GUILayout.Label("kFSW ENGINE ERROR", _badgeStyle!, GUILayout.Width(442f));
                }
                else
                {
                    GUI.contentColor = ColorHost;
                    GUILayout.Label("kFSW: No CPU on vessel", _stripLabelStyle!, GUILayout.Width(442f));
                }

                GUI.contentColor = prev;

                if (GUILayout.Button("X", _btnStyle!, GUILayout.Width(24f)))
                {
                    _executive.CloseTerminal();
                }

                GUILayout.EndHorizontal();
                return;
            }

            GUILayout.BeginHorizontal();

            if (GUILayout.Button("EXPAND", _btnStyle!, GUILayout.Width(58f)))
            {
                IsCollapsed = false;
            }

            GUILayout.Label(_cachedDisplayName, _stripLabelStyle!, GUILayout.Width(110f));

            Color prevColor = GUI.contentColor;
            GUI.contentColor = GetStateColor(_cachedState);
            GUILayout.Label(_cachedStateText, _badgeStyle!, GUILayout.Width(68f));
            GUI.contentColor = prevColor;

            GUILayout.Label(_cachedProgramName, _stripLabelStyle!, GUILayout.Width(116f));
            DrawFuelBar();

            if (GUILayout.Button("X", _btnStyle!, GUILayout.Width(22f)))
            {
                _executive.CloseTerminal();
            }

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(_cachedDisplayStatus, _subBarStyle!, GUILayout.Width(352f), GUILayout.MaxWidth(352f));

            if (GUILayout.Button("RELOAD", _btnStyle!, GUILayout.Width(56f)))
            {
                core.EnqueueReload(keepState: true);
            }

            DrawHaltResumeButton(core);

            if (GUILayout.Button("ABORT", _abortBtnStyle!, GUILayout.Width(50f)))
            {
                core.EnqueueAbort("Flight strip abort");
            }

            GUILayout.EndHorizontal();
        }

        private void DrawHeaderBar(ModuleKFSWCore? core)
        {
            GUILayout.BeginHorizontal();

            if (GUILayout.Button("STRIP", _btnStyle!, GUILayout.Width(48f)))
            {
                IsCollapsed = true;
            }

            if (GUILayout.Button("<", _btnStyle!, GUILayout.Width(22f)))
            {
                _executive.CycleSelectedCore(-1);
            }

            Color prevColor = GUI.contentColor;
            GUI.contentColor = core != null ? GetStateColor(core.State) : ColorTrace;
            GUILayout.Label(_cachedHeaderLabel, _badgeStyle!, GUILayout.Width(280f), GUILayout.MaxWidth(280f));
            GUI.contentColor = prevColor;

            if (GUILayout.Button(">", _btnStyle!, GUILayout.Width(22f)))
            {
                _executive.CycleSelectedCore(1);
            }

            GUILayout.Space(4f);

            bool prevEnabled = GUI.enabled;
            GUI.enabled = core != null;

            if (GUILayout.Button("RELOAD", _btnStyle!, GUILayout.Width(58f)) && core != null)
            {
                core.EnqueueReload(keepState: true);
            }

            DrawHaltResumeButton(core);

            if (GUILayout.Button("ABORT", _abortBtnStyle!, GUILayout.Width(52f)) && core != null)
            {
                core.EnqueueAbort("Operator abort");
            }

            bool hotOn = core != null && core.HotReloadEnabled;
            if (GUILayout.Button("HOT", hotOn ? _activeBtnStyle! : _btnStyle!, GUILayout.Width(38f)) && core != null)
            {
                core.HotReloadEnabled = !core.HotReloadEnabled;
            }

            GUI.enabled = prevEnabled;

            if (GUILayout.Button("ARC", _showArchiveBar ? _activeBtnStyle! : _btnStyle!, GUILayout.Width(38f)))
            {
                _showArchiveBar = !_showArchiveBar;
                if (_showArchiveBar)
                {
                    _archiveEditText = ArchiveSettings.GetArchiveDirectory();
                }
            }

            GUI.enabled = core != null;
            if (GUILayout.Button("CLR", _btnStyle!, GUILayout.Width(36f)) && core != null)
            {
                ClearLog(core);
            }
            GUI.enabled = prevEnabled;

            if (GUILayout.Button("X", _btnStyle!, GUILayout.Width(24f)))
            {
                _executive.CloseTerminal();
            }

            GUILayout.EndHorizontal();
        }

        private void DrawHaltResumeButton(ModuleKFSWCore? core)
        {
            bool isPaused = core != null && core.State == VmState.Paused;
            if (isPaused)
            {
                if (GUILayout.Button("RESUME", _resumeBtnStyle!, GUILayout.Width(58f)) && core != null)
                {
                    core.EnqueueResume();
                }
            }
            else
            {
                if (GUILayout.Button("HALT", _btnStyle!, GUILayout.Width(58f)) && core != null)
                {
                    core.EnqueueHalt();
                }
            }
        }

        private void DrawStatusSubBar(ModuleKFSWCore core)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(_cachedStatusBar, _subBarStyle!, GUILayout.Width(690f), GUILayout.MaxWidth(690f));

            // Keep END button slot always allocated so toggling _autoScroll never shifts TextField control IDs.
            bool prevEnabled = GUI.enabled;
            GUI.enabled = !_autoScroll;
            if (GUILayout.Button("END", _btnStyle!, GUILayout.Width(38f)))
            {
                JumpToBottom();
            }

            GUI.enabled = prevEnabled;
            GUILayout.EndHorizontal();
        }

        private void DrawFuelBar()
        {
            Rect barRect = GUILayoutUtility.GetRect(96f, 14f, GUILayout.Width(96f), GUILayout.MaxWidth(96f));
            barRect.y += 2f;
            barRect.height = 12f;

            if (_trackTex != null)
            {
                GUI.DrawTexture(barRect, _trackTex);
            }

            Texture2D? fillTex = _cachedFuelRatio >= 0.85f
                ? _fillRedTex
                : _cachedFuelRatio >= 0.60f
                    ? _fillAmberTex
                    : _fillGreenTex;

            if (fillTex != null && _cachedFuelRatio > 0f)
            {
                Rect fillRect = new Rect(
                    barRect.x + 1f,
                    barRect.y + 1f,
                    (barRect.width - 2f) * _cachedFuelRatio,
                    barRect.height - 2f);
                GUI.DrawTexture(fillRect, fillTex);
            }

            if (_peakTex != null && _cachedPeakRatio > 0f)
            {
                float peakX = barRect.x + 1f + (barRect.width - 3f) * _cachedPeakRatio;
                GUI.DrawTexture(new Rect(peakX, barRect.y, 2f, barRect.height), _peakTex);
            }

            GUILayout.Label(_cachedFuelText, _stripLabelStyle!, GUILayout.Width(36f));
        }

        private void DrawArchiveBar(ModuleKFSWCore? core)
        {
            Event ev = Event.current;
            if (ev != null &&
                GUI.GetNameOfFocusedControl() == _archiveControlName &&
                (ev.type == EventType.KeyDown || ev.type == EventType.KeyUp))
            {
                bool isReturnKey = ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter;
                bool isReturnChar = ev.character == '\n' || ev.character == '\r';
                if (isReturnKey || isReturnChar)
                {
                    if (ev.type == EventType.KeyDown && isReturnKey)
                    {
                        ApplyArchiveDirectory(core);
                    }

                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.Escape)
                {
                    if (ev.type == EventType.KeyDown)
                    {
                        _showArchiveBar = false;
                        GUI.FocusControl(null);
                        ClearKeyboardLock();
                    }

                    ev.Use();
                }
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Archive:", _subBarStyle!, GUILayout.Width(54f));
            GUI.SetNextControlName(_archiveControlName);
            float arcInputWidth = Mathf.Max(200f, ExpandedWidth - 196f);
            _archiveEditText = GUILayout.TextField(
                _archiveEditText,
                _inputStyle!,
                GUILayout.Width(arcInputWidth),
                GUILayout.Height(24f));

            if (GUILayout.Button("SET", _btnStyle!, GUILayout.Width(40f)))
            {
                ApplyArchiveDirectory(core);
            }

            if (GUILayout.Button("DEF", _btnStyle!, GUILayout.Width(40f)))
            {
                ArchiveSettings.ResetArchiveDirectory();
                _archiveEditText = ArchiveSettings.GetArchiveDirectory();
                core?.Log(LogLevel.Host, "Archive reset to default: " + _archiveEditText);
            }

            if (GUILayout.Button("x", _btnStyle!, GUILayout.Width(22f)))
            {
                _showArchiveBar = false;
                GUI.FocusControl(null);
                ClearKeyboardLock();
            }

            GUILayout.EndHorizontal();
        }

        private void ApplyArchiveDirectory(ModuleKFSWCore? core)
        {
            if (ArchiveSettings.SetArchiveDirectory(_archiveEditText, out string error))
            {
                _archiveEditText = ArchiveSettings.GetArchiveDirectory();
                core?.Log(LogLevel.Host, "Archive set to: " + _archiveEditText);
            }
            else
            {
                core?.Log(LogLevel.Error, error);
            }
        }

        private void DrawLogArea(ModuleKFSWCore? core)
        {
            Event ev = Event.current;
            bool scrollWheelUp = ev != null && ev.type == EventType.ScrollWheel && ev.delta.y < 0f;
            float prevScrollY = _scrollPos.y;
            float measureWidth = Mathf.Max(200f, ExpandedWidth - 28f - ScrollbarReserve);

            GUILayout.BeginVertical(_logBoxStyle!, GUILayout.Width(ExpandedWidth - 16f), GUILayout.MaxWidth(ExpandedWidth - 16f), GUILayout.ExpandHeight(true));
            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.Width(ExpandedWidth - 24f), GUILayout.MaxWidth(ExpandedWidth - 24f), GUILayout.ExpandHeight(true));

            if (core == null)
            {
                Color prev = GUI.contentColor;
                if (!string.IsNullOrEmpty(_executive.EngineLoadError))
                {
                    GUI.contentColor = ColorError;
                    GUILayout.Label("Native engine load error: " + _executive.EngineLoadError, _monoStyle!, GUILayout.Width(measureWidth));
                }
                else
                {
                    GUI.contentColor = ColorHost;
                    GUILayout.Label("No ModuleKFSWCore found on active vessel.", _monoStyle!, GUILayout.Width(measureWidth));
                }

                GUI.contentColor = prev;
            }
            else
            {
                if (ev == null || ev.type == EventType.Layout || core != _lastLogCore)
                {
                    RefreshLogSnapshot(core, measureWidth);
                }

                // Reserve one single layout rect and draw visible lines with GUIStyle.Draw:
                // allocates ZERO Unity control IDs regardless of line count, so streaming logs
                // never shifts the command TextField's keyboardControl ID or drops typing focus!
                Rect contentRect = GUILayoutUtility.GetRect(
                    measureWidth,
                    Mathf.Max(20f, _totalLogHeight),
                    GUILayout.Width(measureWidth),
                    GUILayout.MaxWidth(measureWidth));

                if (ev != null && ev.type == EventType.Repaint && _formattedCount > 0)
                {
                    float viewTop = _scrollPos.y - 24f;
                    float viewBottom = _scrollPos.y + _expandedRect.height + 24f;
                    float y = contentRect.y;
                    float drawWidth = Mathf.Max(measureWidth, contentRect.width);
                    Color prevColor = GUI.contentColor;

                    for (int i = 0; i < _formattedCount; i++)
                    {
                        float h = _lineHeights[i];
                        float relY = y - contentRect.y;
                        if (relY + h >= viewTop && relY <= viewBottom)
                        {
                            GUI.contentColor = GetLogColor(_formattedLevels[i]);
                            _reusableLineContent.text = _formattedLines[i];
                            _monoStyle!.Draw(new Rect(contentRect.x, y, drawWidth, h), _reusableLineContent, false, false, false, false);
                        }

                        y += h;
                    }

                    GUI.contentColor = prevColor;
                }
            }

            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            if (core != null && ev != null)
            {
                if (scrollWheelUp &&
                    ev.mousePosition.x >= 0f && ev.mousePosition.x <= _expandedRect.width &&
                    ev.mousePosition.y >= 36f && ev.mousePosition.y <= _expandedRect.height - 24f)
                {
                    _autoScroll = false;
                    _pendingScrollToBottom = false;
                }
                else if (ev.type == EventType.Repaint)
                {
                    if (_pendingScrollToBottom)
                    {
                        _pendingScrollToBottom = false;
                    }
                    else if (_justCleared)
                    {
                        _justCleared = false;
                    }
                    else if (_scrollPos.y < prevScrollY - 2f)
                    {
                        _autoScroll = false;
                    }
                }
            }
        }

        private void DrawInputBar(ModuleKFSWCore core)
        {
            Event ev = Event.current;
            bool inputFocused = GUI.GetNameOfFocusedControl() == _inputControlName;

            if (ev != null && inputFocused && (ev.type == EventType.KeyDown || ev.type == EventType.KeyUp))
            {
                // Unity 2019.4 on Windows emits two KeyDown events for Return/Tab:
                // (1) keyCode=Return/Tab, character='\0' and (2) keyCode=None, character='\n'/'\t'.
                // Trigger actions strictly on keyCode so Enter and Tab never double-fire!
                bool isReturnKey = ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter;
                bool isReturnChar = ev.character == '\n' || ev.character == '\r';
                bool isTabKey = ev.keyCode == KeyCode.Tab;
                bool isTabChar = ev.character == '\t';

                if (isReturnKey || isReturnChar)
                {
                    if (ev.type == EventType.KeyDown && isReturnKey)
                    {
                        SubmitCommand(core);
                    }

                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.UpArrow)
                {
                    if (ev.type == EventType.KeyDown)
                    {
                        _commandInput = _history.MoveUp(_commandInput);
                        _moveCaretToEnd = true;
                    }

                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.DownArrow)
                {
                    if (ev.type == EventType.KeyDown)
                    {
                        _commandInput = _history.MoveDown(_commandInput);
                        _moveCaretToEnd = true;
                    }

                    ev.Use();
                }
                else if (isTabKey || isTabChar)
                {
                    if (ev.type == EventType.KeyDown && isTabKey)
                    {
                        HandleTabCompletion(core);
                    }

                    ev.Use();
                }
                else if (ev.keyCode == KeyCode.Escape)
                {
                    if (ev.type == EventType.KeyDown)
                    {
                        GUI.FocusControl(null);
                        ClearKeyboardLock();
                    }

                    ev.Use();
                }
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(">", _promptStyle!, GUILayout.Width(14f), GUILayout.Height(24f));
            GUI.SetNextControlName(_inputControlName);
            float cmdInputWidth = Mathf.Max(200f, ExpandedWidth - 90f);
            _commandInput = GUILayout.TextField(
                _commandInput,
                _inputStyle!,
                GUILayout.Width(cmdInputWidth),
                GUILayout.Height(24f));

            if (GUILayout.Button("RUN", _btnStyle!, GUILayout.Width(44f), GUILayout.Height(24f)))
            {
                SubmitCommand(core);
            }

            GUILayout.EndHorizontal();

            if (ev != null && ev.type == EventType.Repaint)
            {
                if (_focusCommandNextDraw)
                {
                    GUI.FocusControl(_inputControlName);
                    _focusCommandNextDraw = false;
                }

                if (_moveCaretToEnd && GUI.GetNameOfFocusedControl() == _inputControlName)
                {
                    if (GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor editor)
                    {
                        editor.cursorIndex = _commandInput.Length;
                        editor.selectIndex = _commandInput.Length;
                    }

                    _moveCaretToEnd = false;
                }
            }
        }

        private void SubmitCommand(ModuleKFSWCore core)
        {
            string cmd = _commandInput;
            _commandInput = string.Empty;
            _history.Push(cmd);
            _history.ResetCursor();
            _executive.ExecuteCommand(core, cmd);
            JumpToBottom();
            _focusCommandNextDraw = true;
            _moveCaretToEnd = true;
        }

        private void HandleTabCompletion(ModuleKFSWCore core)
        {
            string[] archiveFiles = ArchiveSettings.ListWasmFiles();
            List<string> guestCommands = CommandProcessor.ExtractManifestCommandNames(core.CommandManifestJson);
            string completed = CommandProcessor.Complete(_commandInput, archiveFiles, guestCommands, out IReadOnlyList<string> matches);
            _commandInput = completed;
            _focusCommandNextDraw = true;
            _moveCaretToEnd = true;

            if (matches.Count > 1)
            {
                core.Log(LogLevel.Host, "Matches: " + string.Join("  ", matches));
                JumpToBottom();
            }
        }

        private void JumpToBottom()
        {
            _autoScroll = true;
            _scrollPos.y = Mathf.Max(0f, _totalLogHeight + 1000f);
            _pendingScrollToBottom = true;
        }

        private float MeasureLineHeight(string line, float width)
        {
            _reusableLineContent.text = line;
            return Mathf.Max(15f, _monoStyle!.CalcHeight(_reusableLineContent, width));
        }

        private void RefreshLogSnapshot(ModuleKFSWCore core, float measureWidth)
        {
            LogRingBuffer buffer = core.LogBuffer;
            int requiredCap = Math.Max(512, buffer.Capacity);
            if (_entrySnapshot.Length < requiredCap)
            {
                _entrySnapshot = new LogEntry[requiredCap];
                _formattedLines = new string[requiredCap];
                _formattedLevels = new LogLevel[requiredCap];
                _lineHeights = new float[requiredCap];
                _lastFormattedSeq = 0u;
                _formattedCount = 0;
                _totalLogHeight = 0f;
            }

            bool widthChanged = Mathf.Abs(measureWidth - _lastMeasureWidth) > 2f;
            uint version = buffer.Version;
            int count = buffer.Count;
            if (!widthChanged && core == _lastLogCore && version == _lastLogVersion && count == _lastLogCount)
            {
                return;
            }

            bool switchedCore = core != _lastLogCore;
            bool appendedIncrementally = false;

            if (!widthChanged && !switchedCore && count > 0 && _formattedCount > 0 && version > _lastFormattedSeq)
            {
                uint delta = version - _lastFormattedSeq;
                if (delta <= (uint)count && delta <= (uint)buffer.Capacity)
                {
                    int addCount = (int)delta;
                    int startIdx = count - addCount;
                    if (buffer.TryGetAt(startIdx, out LogEntry firstNew) && firstNew.Sequence == _lastFormattedSeq + 1)
                    {
                        int cap = _formattedLines.Length;
                        int newTotal = _formattedCount + addCount;
                        if (newTotal > cap)
                        {
                            int drop = newTotal - cap;
                            int keep = Math.Max(0, _formattedCount - drop);
                            for (int d = 0; d < drop && d < _formattedCount; d++)
                            {
                                _totalLogHeight -= _lineHeights[d];
                            }

                            if (keep > 0)
                            {
                                Array.Copy(_formattedLines, drop, _formattedLines, 0, keep);
                                Array.Copy(_formattedLevels, drop, _formattedLevels, 0, keep);
                                Array.Copy(_lineHeights, drop, _lineHeights, 0, keep);
                            }

                            _formattedCount = keep;
                            if (_totalLogHeight < 0f)
                            {
                                _totalLogHeight = 0f;
                            }
                        }

                        uint lastSeq = _lastFormattedSeq;
                        for (int i = 0; i < addCount; i++)
                        {
                            if (buffer.TryGetAt(startIdx + i, out LogEntry entry))
                            {
                                string formatted = FormatLogEntry(entry);
                                float h = MeasureLineHeight(formatted, measureWidth);
                                _formattedLevels[_formattedCount] = entry.Level;
                                _formattedLines[_formattedCount] = formatted;
                                _lineHeights[_formattedCount] = h;
                                _totalLogHeight += h;
                                _formattedCount++;
                                lastSeq = entry.Sequence;
                            }
                        }

                        _lastFormattedSeq = lastSeq;
                        appendedIncrementally = true;
                    }
                }
            }

            if (!appendedIncrementally)
            {
                _totalLogHeight = 0f;
                if (count == 0)
                {
                    if (_formattedCount > 0)
                    {
                        Array.Clear(_formattedLines, 0, _formattedCount);
                    }

                    _formattedCount = 0;
                    _lastFormattedSeq = 0u;
                }
                else
                {
                    int copied = buffer.CopyTo(_entrySnapshot);
                    for (int i = 0; i < copied; i++)
                    {
                        LogEntry entry = _entrySnapshot[i];
                        string formatted = FormatLogEntry(entry);
                        float h = MeasureLineHeight(formatted, measureWidth);
                        _formattedLevels[i] = entry.Level;
                        _formattedLines[i] = formatted;
                        _lineHeights[i] = h;
                        _totalLogHeight += h;
                    }

                    _formattedCount = copied;
                    _lastFormattedSeq = copied > 0 ? _entrySnapshot[copied - 1].Sequence : 0u;
                }
            }

            _lastMeasureWidth = measureWidth;
            _lastLogCore = core;
            _lastLogVersion = version;
            _lastLogCount = count;

            if (switchedCore || _autoScroll)
            {
                JumpToBottom();
            }
        }

        private void RefreshMetaCache(ModuleKFSWCore? core)
        {
            if (core == null)
            {
                if (_cachedMetaCore != null || _cachedHeaderLabel != "<no CPU>")
                {
                    _cachedMetaCore = null;
                    _cachedHeaderLabel = "<no CPU>";
                    _cachedStatusBar = string.Empty;
                    _cachedDisplayStatus = string.Empty;
                    _cachedProgramName = "<none>";
                    _cachedStateText = "IDLE";
                    _cachedFuelRatio = 0f;
                    _cachedPeakRatio = 0f;
                    _cachedFuelText = "0%";
                }

                return;
            }

            VmState state = core.State;
            int hardwareTier = core.HardwareTier;
            string displayName = core.DisplayName ?? string.Empty;
            string programPath = core.LoadedProgramPath ?? string.Empty;
            string statusLine = core.StatusLine ?? string.Empty;
            string lastError = core.LastError ?? string.Empty;
            ulong lastFuel = core.LastFuelUsed;
            ulong peakFuel = core.PeakFuelUsed;
            ulong fuelBudget = core.FuelBudget;
            bool authority = core.HasControlAuthority;

            if (core == _cachedMetaCore &&
                state == _cachedState &&
                hardwareTier == _cachedHardwareTier &&
                string.Equals(displayName, _cachedDisplayName, StringComparison.Ordinal) &&
                string.Equals(programPath, _cachedProgramPath, StringComparison.Ordinal) &&
                string.Equals(statusLine, _cachedStatusLine, StringComparison.Ordinal) &&
                string.Equals(lastError, _cachedLastError, StringComparison.Ordinal) &&
                lastFuel == _cachedLastFuel &&
                peakFuel == _cachedPeakFuel &&
                fuelBudget == _cachedFuelBudget &&
                authority == _cachedAuthority)
            {
                return;
            }

            _cachedMetaCore = core;
            _cachedState = state;
            _cachedHardwareTier = hardwareTier;
            _cachedDisplayName = displayName;
            _cachedProgramPath = programPath;
            _cachedProgramName = string.IsNullOrEmpty(programPath) ? "<none>" : Path.GetFileName(programPath);
            _cachedStateText = state.ToString().ToUpperInvariant();
            _cachedStatusLine = statusLine;
            _cachedLastError = lastError;
            _cachedLastFuel = lastFuel;
            _cachedPeakFuel = peakFuel;
            _cachedFuelBudget = fuelBudget;
            _cachedAuthority = authority;

            _cachedHeaderLabel = $"[T{hardwareTier}] {displayName} [{state}]";

            if (fuelBudget > 0UL)
            {
                _cachedFuelRatio = Mathf.Clamp01((float)((double)lastFuel / fuelBudget));
                _cachedPeakRatio = Mathf.Clamp01((float)((double)peakFuel / fuelBudget));
                _cachedFuelText = $"{Mathf.RoundToInt(_cachedFuelRatio * 100f)}%";
            }
            else
            {
                _cachedFuelRatio = 0f;
                _cachedPeakRatio = 0f;
                _cachedFuelText = "0%";
            }

            _cachedDisplayStatus = (state == VmState.Faulted || state == VmState.Brownout) && !string.IsNullOrEmpty(lastError)
                ? "ERR: " + lastError
                : statusLine;

            string authText = authority ? "ACTIVE" : "PASSIVE";
            string fuelText = fuelBudget > 0
                ? $"{lastFuel}/{fuelBudget} ({(100.0 * lastFuel / fuelBudget):F1}%)"
                : $"{lastFuel}";

            string note = (state == VmState.Faulted || state == VmState.Brownout) && !string.IsNullOrEmpty(lastError)
                ? " | ERR: " + lastError
                : !string.IsNullOrEmpty(statusLine)
                    ? " | " + statusLine
                    : string.Empty;

            _cachedStatusBar = $"PRG: {_cachedProgramName} | AUTH: {authText} | CYCLES: {fuelText}{note}";
        }

        private bool IsTextInputFocused()
        {
            string focused = GUI.GetNameOfFocusedControl();
            return focused == _inputControlName || (_showArchiveBar && focused == _archiveControlName);
        }

        private void UpdateKeyboardLock(bool uiHidden, bool suppressInputLock)
        {
            bool shouldLock = _isVisible && !_collapsed && !uiHidden && !suppressInputLock && IsTextInputFocused();
            if (shouldLock && !_keyboardLockActive)
            {
                InputLockManager.SetControlLock(KeyboardLockMask, _keyboardLockId);
                _keyboardLockActive = true;
            }
            else if (!shouldLock && _keyboardLockActive)
            {
                ClearKeyboardLock();
            }
        }

        private void UpdateHoverScrollLock(bool uiHidden, bool suppressInputLock, Rect activeRect, Event? ev)
        {
            if (!_isVisible || uiHidden || suppressInputLock || _suppressInputLockThisFrame)
            {
                ClearHoverLock();
                return;
            }

            Vector2 mouseGui = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool hovering = activeRect.Contains(mouseGui) || (ev != null && activeRect.Contains(ev.mousePosition));
            if (hovering && !_hoverLockActive)
            {
                InputLockManager.SetControlLock(HoverScrollLockMask, _hoverLockId);
                _hoverLockActive = true;
            }
            else if (!hovering && _hoverLockActive)
            {
                ClearHoverLock();
            }
        }

        private void EnsureInitialized()
        {
            if (!_rectsInitialized)
            {
                float ex = Mathf.Max(16f, (Screen.width - ExpandedWidth) * 0.5f);
                float ey = Mathf.Max(80f, Screen.height - ExpandedHeight - 96f);
                _expandedRect = new Rect(ex, ey, ExpandedWidth, ExpandedHeight);

                float sx = Mathf.Max(12f, (Screen.width - StripWidth) * 0.5f);
                float sy = 84f;
                _stripRect = new Rect(sx, sy, StripWidth, StripHeight);
                _rectsInitialized = true;
            }

            if (_windowBgTex == null)
            {
                _windowBgTex = MakeBorderedTexture(
                    new Color(0.06f, 0.08f, 0.11f, 0.95f),
                    new Color(0.30f, 0.40f, 0.50f, 1.00f));
            }

            if (_stripBgTex == null)
            {
                _stripBgTex = MakeBorderedTexture(
                    new Color(0.06f, 0.08f, 0.11f, 0.95f),
                    new Color(0.30f, 0.40f, 0.50f, 1.00f));
            }

            if (_logBgTex == null)
            {
                _logBgTex = MakeBorderedTexture(
                    new Color(0.03f, 0.04f, 0.06f, 0.96f),
                    new Color(0.18f, 0.24f, 0.30f, 1.00f));
            }

            if (_inputBgTex == null)
            {
                _inputBgTex = MakeBorderedTexture(
                    new Color(0.03f, 0.04f, 0.06f, 0.98f),
                    new Color(0.28f, 0.46f, 0.56f, 1.00f));
            }

            if (_btnBgTex == null)
            {
                _btnBgTex = MakeBorderedTexture(
                    new Color(0.14f, 0.18f, 0.23f, 0.98f),
                    new Color(0.32f, 0.40f, 0.48f, 1.00f));
            }

            if (_btnHoverTex == null)
            {
                _btnHoverTex = MakeBorderedTexture(
                    new Color(0.22f, 0.28f, 0.36f, 1.00f),
                    new Color(0.45f, 0.65f, 0.78f, 1.00f));
            }

            if (_trackTex == null) _trackTex = MakeSolidTexture(new Color(0.12f, 0.14f, 0.17f, 0.98f));
            if (_fillGreenTex == null) _fillGreenTex = MakeSolidTexture(new Color(0.24f, 0.85f, 0.48f, 1.0f));
            if (_fillAmberTex == null) _fillAmberTex = MakeSolidTexture(new Color(0.96f, 0.72f, 0.18f, 1.0f));
            if (_fillRedTex == null) _fillRedTex = MakeSolidTexture(new Color(0.95f, 0.25f, 0.24f, 1.0f));
            if (_peakTex == null) _peakTex = MakeSolidTexture(new Color(1.0f, 1.0f, 1.0f, 0.95f));

            if (_stylesInitialized || GUI.skin == null)
            {
                return;
            }

            try
            {
                _monoFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Consolas", "Courier New", "Liberation Mono", "DejaVu Sans Mono", "Menlo" },
                    12);
            }
            catch
            {
                _monoFont = null;
            }

            _windowStyle = BuildOpaqueWindowStyle(_windowBgTex, new RectOffset(8, 8, 22, 8));
            _stripWindowStyle = BuildOpaqueWindowStyle(_stripBgTex, new RectOffset(6, 6, 5, 5));

            _logBoxStyle = new GUIStyle(GUI.skin.box)
            {
                border = new RectOffset(2, 2, 2, 2),
                padding = new RectOffset(4, 4, 3, 3),
                margin = new RectOffset(0, 0, 2, 2),
            };
            _logBoxStyle.normal.background = _logBgTex;

            _monoStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true,
                richText = false,
                padding = new RectOffset(2, 2, 0, 1),
                margin = new RectOffset(0, 0, 0, 0),
            };
            if (_monoFont != null)
            {
                _monoStyle.font = _monoFont;
            }
            _monoStyle.normal.textColor = ColorInfo;

            _inputStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 12,
                richText = false,
                wordWrap = false,
                clipping = TextClipping.Clip,
                alignment = TextAnchor.MiddleLeft,
                fixedHeight = 24f,
                border = new RectOffset(2, 2, 2, 2),
                padding = new RectOffset(6, 6, 2, 2),
            };
            if (_monoFont != null)
            {
                _inputStyle.font = _monoFont;
            }
            ApplyTextureAllStates(_inputStyle, _inputBgTex);
            _inputStyle.normal.textColor = ColorInfo;
            _inputStyle.focused.textColor = Color.white;
            _inputStyle.hover.textColor = Color.white;
            _inputStyle.active.textColor = Color.white;

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                border = new RectOffset(2, 2, 2, 2),
                padding = new RectOffset(4, 4, 2, 2),
                fixedHeight = 20f,
            };
            _btnStyle.normal.background = _btnBgTex;
            _btnStyle.onNormal.background = _btnBgTex;
            _btnStyle.hover.background = _btnHoverTex;
            _btnStyle.onHover.background = _btnHoverTex;
            _btnStyle.active.background = _btnHoverTex;
            _btnStyle.onActive.background = _btnHoverTex;
            _btnStyle.focused.background = _btnBgTex;
            _btnStyle.onFocused.background = _btnBgTex;
            _btnStyle.normal.textColor = new Color(0.90f, 0.94f, 0.98f);
            _btnStyle.hover.textColor = Color.white;

            _activeBtnStyle = new GUIStyle(_btnStyle);
            _activeBtnStyle.normal.textColor = new Color(0.28f, 0.96f, 0.80f);
            _activeBtnStyle.hover.textColor = new Color(0.50f, 1.00f, 0.88f);

            _resumeBtnStyle = new GUIStyle(_btnStyle);
            _resumeBtnStyle.normal.textColor = ColorResume;
            _resumeBtnStyle.hover.textColor = new Color(0.60f, 1.00f, 0.76f);

            _abortBtnStyle = new GUIStyle(_btnStyle);
            _abortBtnStyle.normal.textColor = new Color(1.00f, 0.38f, 0.34f);
            _abortBtnStyle.hover.textColor = new Color(1.00f, 0.58f, 0.54f);

            _badgeStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                richText = false,
                wordWrap = false,
                clipping = TextClipping.Clip,
            };

            _stripLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                richText = false,
                wordWrap = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(2, 2, 1, 1),
            };
            _stripLabelStyle.normal.textColor = new Color(0.92f, 0.95f, 0.98f);

            _subBarStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                richText = false,
                wordWrap = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(2, 2, 1, 1),
            };
            _subBarStyle.normal.textColor = new Color(0.84f, 0.90f, 0.96f);

            _promptStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
            };
            if (_monoFont != null)
            {
                _promptStyle.font = _monoFont;
            }
            _promptStyle.normal.textColor = ColorHost;

            _stylesInitialized = true;
        }

        private GUIStyle BuildOpaqueWindowStyle(Texture2D bgTex, RectOffset padding)
        {
            GUIStyle style = new GUIStyle(GUI.skin.window)
            {
                border = new RectOffset(2, 2, 2, 2),
                padding = padding,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.UpperCenter,
            };
            ApplyTextureAllStates(style, bgTex);
            style.normal.textColor = new Color(0.88f, 0.94f, 0.99f);
            style.onNormal.textColor = new Color(0.88f, 0.94f, 0.99f);
            style.focused.textColor = Color.white;
            style.onFocused.textColor = Color.white;
            return style;
        }

        private static void ApplyTextureAllStates(GUIStyle style, Texture2D tex)
        {
            style.normal.background = tex;
            style.onNormal.background = tex;
            style.hover.background = tex;
            style.onHover.background = tex;
            style.active.background = tex;
            style.onActive.background = tex;
            style.focused.background = tex;
            style.onFocused.background = tex;
        }

        private static Texture2D MakeSolidTexture(Color color)
        {
            Texture2D tex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
            };
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeBorderedTexture(Color fill, Color border)
        {
            const int size = 8;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
            };
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool isBorder = x == 0 || y == 0 || x == size - 1 || y == size - 1;
                    tex.SetPixel(x, y, isBorder ? border : fill);
                }
            }

            tex.Apply();
            return tex;
        }

        private static void DestroyTex(ref Texture2D? tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }

        private static void ClampRect(ref Rect rect, float fallbackHeight)
        {
            float height = rect.height > 1f ? rect.height : fallbackHeight;
            float maxX = Mathf.Max(0f, Screen.width - rect.width);
            float maxY = Mathf.Max(0f, Screen.height - height);
            rect.x = Mathf.Clamp(rect.x, 0f, maxX);
            rect.y = Mathf.Clamp(rect.y, 0f, maxY);
        }

        private static string FormatLogEntry(in LogEntry entry)
        {
            string tag = entry.Level switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Info => "INF",
                LogLevel.Warn => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Host => "HST",
                _ => "LOG",
            };

            if (entry.Level == LogLevel.Host && entry.Message.StartsWith("> ", StringComparison.Ordinal))
            {
                return entry.Message;
            }

            return $"[{entry.Met:F1}] [{tag}] {entry.Message}";
        }

        private static Color GetLogColor(LogLevel level)
        {
            return level switch
            {
                LogLevel.Trace => ColorTrace,
                LogLevel.Debug => ColorDebug,
                LogLevel.Info => ColorInfo,
                LogLevel.Warn => ColorWarn,
                LogLevel.Error => ColorError,
                LogLevel.Host => ColorHost,
                _ => ColorInfo,
            };
        }

        private static Color GetStateColor(VmState state)
        {
            return state switch
            {
                VmState.Running => new Color(0.32f, 0.96f, 0.56f),
                VmState.Paused => new Color(1.00f, 0.84f, 0.28f),
                VmState.Faulted => new Color(1.00f, 0.30f, 0.28f),
                VmState.Brownout => new Color(1.00f, 0.55f, 0.22f),
                _ => new Color(0.75f, 0.80f, 0.86f),
            };
        }
    }
}
