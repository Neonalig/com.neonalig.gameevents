#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using JetBrains.Annotations;
using Neonalig.Core.Editor;
using Neonalig.Extensions;
using Neonalig.Hashing;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Neonalig.GameEvents.Editor
{
    internal sealed class GameEventViewer : EditorWindow, ISerializationCallbackReceiver
    {
        [MenuItem("Neonalig/View/Game Events", false, priority = 2050)]
        public static void ShowWindow()
        {
            var window = GetWindow<GameEventViewer>();
            window.titleContent = new GUIContent("Game Events", EditorGUIUtility.FindTexture("UnityEditor.ConsoleWindow"));
            window.Show();
        }

        [SerializeReference] private List<GameEventHolder> _events = new();
        private readonly List<SerializedObject> _filtered = new();
        private bool _filterIsDirty = true;

        [SerializeField] private Vector2 _scroll = Vector2.zero;
        [SerializeField] private string _search = string.Empty;
        [SerializeField] private int _selectedIndex = -1;

        #region Listener Injection

        private bool _isListening = false;

        // We keep these so we can re-sub/unsub cleanly even across editor state changes.
        private GameEventSystem.EventPublishedDelegate<GameEvent>? _onEventSentHandler;
        private GameEventSystem.WeakEventPublishedDelegate? _onWeakEventSentHandler;
        private GameEventSystem.EventPublishedDelegate<GameEvent>? _onUnhandledEventSentHandler;
        private GameEventSystem.WeakEventPublishedDelegate? _onUnhandledWeakEventSentHandler;

        private void StartListening()
        {
            if (_isListening)
                return;

            // Static system: safe to subscribe any time we're in play mode.
            _isListening = true;

            _onEventSentHandler ??= OnEventSent;
            _onWeakEventSentHandler ??= OnWeakEventSent;
            _onUnhandledEventSentHandler ??= OnUnhandledEventSent;
            _onUnhandledWeakEventSentHandler ??= OnWeakUnhandledEventSent;

            GameEventSystem.OnEventPublished += _onEventSentHandler;
            GameEventSystem.OnWeakEventPublished += _onWeakEventSentHandler;
            GameEventSystem.OnUnhandledEventPublished += _onUnhandledEventSentHandler;
            GameEventSystem.OnUnhandledWeakEventPublished += _onUnhandledWeakEventSentHandler;
        }

        private void StopListening()
        {
            if (!_isListening)
                return;

            _isListening = false;

            // Remove if previously added (null-conditional for safety).
            if (_onEventSentHandler is { } a) GameEventSystem.OnEventPublished -= a;
            if (_onWeakEventSentHandler is { } b) GameEventSystem.OnWeakEventPublished -= b;
            if (_onUnhandledEventSentHandler is { } c) GameEventSystem.OnUnhandledEventPublished -= c;
            if (_onUnhandledWeakEventSentHandler is { } d) GameEventSystem.OnUnhandledWeakEventPublished -= d;
        }

        private void OnEnable()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            SceneManager.sceneLoaded += OnSceneLoaded;

            if (EditorApplication.isPlaying)
                StartListening();

            _filterIsDirty = true;
        }

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            SceneManager.sceneLoaded -= OnSceneLoaded;

            StopListening();
        }

        private void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            switch (state)
            {
                case PlayModeStateChange.EnteredEditMode:
                    StopListening();
                    break;
                case PlayModeStateChange.EnteredPlayMode:
                    StartListening();
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    // Ensure we stop before quit/teardown.
                    StopListening();
                    break;
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Static system: no instance changes to track.
            // If configured, you may still want to clear on scene changes (treat as "instance lost" equivalent).
            if (_isListening && ClearOnInstanceLost)
                Clear();
        }

        private void OnDestroy()
        {
            Clear();
        }

        #endregion

        #region Event Management

        private void OnEventSent(GameEvent e) => AddEvent(e);
        private void OnUnhandledEventSent(GameEvent e) => AddEvent(e, isUnhandled: true);

        private void OnWeakEventSent(object e)
        {
            if (e is GameEvent gameEvent)
                AddEvent(gameEvent, isWeak: true);
            else
                Debug.LogWarning($"Weak event sent with wrong type: {e.GetType()}");
        }

        private void OnWeakUnhandledEventSent(object e)
        {
            if (e is GameEvent gameEvent)
                AddEvent(gameEvent, isWeak: true, isUnhandled: true);
            else
                Debug.LogWarning($"Weak unhandled event sent with wrong type: {e.GetType()}");
        }

        private void AddEvent(GameEvent e, bool isWeak = false, bool isUnhandled = false)
        {
            var trace = new StackTrace(1, fNeedFileInfo: true);
            uint hash;

            if (Collapse)
            {
                hash = trace.GetFnv32Hash();

                // If we already have an event with the same hash, increment its count.
                foreach (GameEventHolder existing in _events)
                {
                    if (existing.Hash == hash)
                    {
                        existing.Times++;
                        Repaint();
                        return;
                    }
                }
            }
            else
            {
                hash = 0u;
            }

            // Otherwise (or if collapsing is disabled), create a new event holder.
            var holder = CreateInstance<GameEventHolder>();
            holder.Init(
                e,
                isWeak,
                isUnhandled,
                trace,
                hash,
                GameEventSystem.GetListeners(e) // static debug accessor now
            );
            holder.hideFlags = HideFlags.HideAndDontSave;
            _events.Add(holder);

            if (IsPaused || !MatchesFilter(holder))
                return;

            _filtered.Add(new SerializedObject(holder));
            Repaint();
        }

        public static void OpenInCodeEditor(string filePath, int lineNumber, int columnNumber)
        {
            if (string.IsNullOrEmpty(filePath))
                return;

            string editorPath = EditorPrefs.GetString("kScriptsDefaultApp");

            StringBuilder arguments = new();
            string executable = Path.GetFileNameWithoutExtension(editorPath);

            if (executable.Equals("code", StringComparison.OrdinalIgnoreCase)) // Visual Studio Code
            {
                // 'code --goto "<filename>:<line>:<column>"'
                arguments.Append("--goto \"");
                arguments.Append(filePath);
                if (lineNumber > 0)
                {
                    arguments.Append(':');
                    arguments.Append(lineNumber);
                    if (columnNumber > 0)
                    {
                        arguments.Append(':');
                        arguments.Append(columnNumber);
                    }
                }
            }
            else if (executable.Equals("devenv", StringComparison.OrdinalIgnoreCase)) // Visual Studio
            {
                // 'devenv /edit "<filename>" /command "Edit.GoTo <line>"'
                arguments.Append("/edit \"");
                arguments.Append(filePath);
                arguments.Append("\"");
                if (lineNumber > 0)
                {
                    arguments.Append(" /command \"Edit.GoTo ");
                    arguments.Append(lineNumber);
                    // Visual Studio does not support column numbers
                    arguments.Append('"');
                }
            }
            else if (executable.Equals("rider", StringComparison.OrdinalIgnoreCase) || executable.Equals("rider64", StringComparison.OrdinalIgnoreCase)) // JetBrains Rider
            {
                // 'rider --line <line> --column <column> "<filename>"'
                if (lineNumber > 0)
                {
                    arguments.Append("--line ").Append(lineNumber);
                    // Rider uses 0-based column numbers (yet displays them as 1-based)
                    if (columnNumber > 0)
                        arguments.Append(" --column ").Append(columnNumber - 1);
                }
                if (arguments.Length > 0)
                    arguments.Append(' ');
                arguments.Append('"').Append(filePath).Append('"');
            }
            else
            {
                Debug.LogWarning("Unsupported editor. Opening file without line and column specification.");
                arguments.Append('"').Append(filePath).Append('"');
            }

            string args = arguments.ToString();
            Debug.Log($"Opening '{editorPath}' with arguments: {args}");

            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = editorPath,
                        Arguments = args,
                        UseShellExecute = true
                    }
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to open file '{filePath}' in editor '{editorPath}'. See below for more details.");
                Debug.LogException(e);

                // Fallback to opening the file in the default application
                Application.OpenURL(filePath);
            }
        }

        private sealed class GameEventHolder : ScriptableObject
        {
            [SerializeReference, UsedImplicitly] public GameEvent? GameEvent = null;
            [SerializeField] public bool IsWeak = false;
            [SerializeField] public bool IsUnhandled = false;
            [SerializeField] public string NiceName = string.Empty;
            [SerializeField] public int Timestamp = 0;
            [SerializeField] public Color EventColour = Color.white;

            [SerializeField] public string StackTrace = string.Empty;
            [SerializeField] public string FilePath = string.Empty;
            [SerializeField] public int LineNumber = -1;
            [SerializeField] public int ColumnNumber = -1;

            [SerializeField] public uint Hash = 0;
            [SerializeField] public int Times = 1;

            public DateTime TimestampUTC => DateTimeOffset.FromUnixTimeSeconds(Timestamp).DateTime;
            public DateTime TimestampLocal => TimestampUTC.ToLocalTime();

            public bool CanOpenInEditor => !string.IsNullOrEmpty(FilePath);
            public bool ProvidesStackTrace => !string.IsNullOrEmpty(StackTrace);
            public bool HasListeners => Listeners.Count > 0;

            // 'StackTraceObj' is known not to persist across assembly reloads, so we handle scenarios where the stack trace has been discarded safely.
            public StackTrace? StackTraceObj { get; private set; } = null;

            // 'Listeners' is also known not to persist across assembly reloads.
            public IReadOnlyList<MethodBase> Listeners { get; private set; } = Array.Empty<MethodBase>();

            public void Init(GameEvent gameEvent, bool isWeak, bool isUnhandled, StackTrace trace, uint hash, params Delegate[] listeners)
            {
                GameEvent = gameEvent;
                Type eventType = gameEvent.GetType();
                IsWeak = isWeak;
                IsUnhandled = isUnhandled;
                EventColour = eventType.GetUniqueColor(s: 0.5f, v: 0.9f);
                string eventName = eventType.Name;
                if (eventName.EndsWith("Event", StringComparison.Ordinal))
                    eventName = eventName[..^"Event".Length];
                NiceName = eventName.GetColoredString(EventColour);
                Timestamp = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                StackTraceObj = trace;
                StackTrace = trace.ToString();
                Hash = hash;

                // Find the frame which called into GameEventSystem (static).
                int i = 0;
                bool enteredEventSystem = false;
                StackFrame? callerFrame = null;

                for (; i < StackTraceObj.FrameCount; i++)
                {
                    StackFrame frame = StackTraceObj.GetFrame(i);
                    MethodBase method = frame.GetMethod();
                    if (method.DeclaringType == typeof(GameEventSystem))
                    {
                        enteredEventSystem = true;
                        continue;
                    }
                    if (enteredEventSystem && method.DeclaringType != typeof(GameEventSystem))
                    {
                        callerFrame = frame;
                        break;
                    }
                }

                if (callerFrame?.GetFileName() is { } file)
                {
                    FilePath = file;
                    LineNumber = callerFrame.GetFileLineNumber();
                    ColumnNumber = callerFrame.GetFileColumnNumber();
                }

                Listeners = listeners.Select(d => d.Method).ToArray();
            }

            public void OpenInCodeEditor()
            {
                GameEventViewer.OpenInCodeEditor(FilePath, LineNumber, ColumnNumber);
            }
        }

        #endregion

        #region Configuration

        private const string _KEY = "GameEventViewer";

        private const string _KEY_SHOW_TIMESTAMPS = _KEY + ".ShowTimestamps";
        public static bool ShowTimestamps
        {
            get => EditorPrefs.GetBool(_KEY_SHOW_TIMESTAMPS, true);
            set => EditorPrefs.SetBool(_KEY_SHOW_TIMESTAMPS, value);
        }

        private const string _KEY_IS_PAUSED = _KEY + ".IsPaused";
        public static bool IsPaused
        {
            get => EditorPrefs.GetBool(_KEY_IS_PAUSED, false);
            set => EditorPrefs.SetBool(_KEY_IS_PAUSED, value);
        }

        private const string _KEY_COLLAPSE = _KEY + ".Collapse";
        public static bool Collapse
        {
            get => EditorPrefs.GetBool(_KEY_COLLAPSE, false);
            set => EditorPrefs.SetBool(_KEY_COLLAPSE, value);
        }

        private const string _KEY_CLEAR_ON_PLAY = _KEY + ".ClearOnPlay";
        public static bool ClearOnPlay
        {
            get => EditorPrefs.GetBool(_KEY_CLEAR_ON_PLAY, true);
            set => EditorPrefs.SetBool(_KEY_CLEAR_ON_PLAY, value);
        }

        private const string _KEY_CLEAR_ON_RECOMPILE = _KEY + ".ClearOnRecompile";
        public static bool ClearOnRecompile
        {
            get => EditorPrefs.GetBool(_KEY_CLEAR_ON_RECOMPILE, true);
            set => EditorPrefs.SetBool(_KEY_CLEAR_ON_RECOMPILE, value);
        }

        private const string _KEY_CLEAR_ON_INSTANCE_LOST = _KEY + ".ClearOnInstanceLost";
        public static bool ClearOnInstanceLost
        {
            get => EditorPrefs.GetBool(_KEY_CLEAR_ON_INSTANCE_LOST, false);
            set => EditorPrefs.SetBool(_KEY_CLEAR_ON_INSTANCE_LOST, value);
        }

        [DidReloadScripts]
        private static void OnScriptsReloaded()
        {
            if (ClearOnRecompile)
            {
                foreach (GameEventViewer window in Resources.FindObjectsOfTypeAll<GameEventViewer>())
                    window.Clear();
            }
        }

        [InitializeOnEnterPlayMode]
        private static void OnEnterPlayMode()
        {
            if (ClearOnPlay)
            {
                foreach (GameEventViewer window in Resources.FindObjectsOfTypeAll<GameEventViewer>())
                    window.Clear();
            }
        }

        #endregion

        #region Styles

        private static GUIStyle? _leftAlignedGreyMiniLabelStyle;
        public static GUIStyle LeftAlignedGreyMiniLabelStyle => _leftAlignedGreyMiniLabelStyle ??= new GUIStyle(EditorStyles.centeredGreyMiniLabel)
        {
            alignment = TextAnchor.MiddleLeft,
        };

        private static GUIStyle? _colouredLogStyle;
        public static GUIStyle ColouredLogStyle => _colouredLogStyle ??= new GUIStyle(EditorStyles.wordWrappedLabel)
        {
            richText = true,
        };

        private static GUIStyle? _miniColouredLogStyle;
        public static GUIStyle MiniColouredLogStyle => _miniColouredLogStyle ??= new GUIStyle(EditorStyles.wordWrappedMiniLabel)
        {
            richText = true,
        };

        private static GUIStyle? _miniHandleStyle;
        public static GUIStyle MiniHandleStyle => _miniHandleStyle ??= new GUIStyle(EditorStyles.label)
        {
            fontSize = EditorStyles.miniLabel.fontSize,
        };

        private static GUIStyle? _centreAlignedIconButtonStyle;
        public static GUIStyle CentreAlignedIconButtonStyle => _centreAlignedIconButtonStyle ??= new GUIStyle(EditorStyles.iconButton)
        {
            alignment = TextAnchor.MiddleCenter,
        };

        private static GUIStyle? _countBadgeStyle;
        public static GUIStyle CountBadgeStyle => _countBadgeStyle ??= new GUIStyle("CN CountBadge")
        {
            alignment = TextAnchor.MiddleCenter,
        };

        private static readonly Color32 _firstRow = new(0x00, 0x00, 0x00, 0x00);
        private static readonly Color32 _secondRow = new(0xFF, 0xFF, 0xFF, 0x07);
        private static readonly Color32 _selectedRow = new(0x00, 0x80, 0xFF, 0x3F);

        private static readonly Color32 _orphanedFirstRow = new(0xFF, 0x00, 0x00, 0x07);
        private static readonly Color32 _orphanedSecondRow = new(0xFF, 0x00, 0x00, 0x0F);
        private static readonly Color32 _orphanedSelectedRow = new(0xFF, 0x00, 0x00, 0x3F);

        public static Color32 GetRowColour(int index, bool orphaned, bool selected)
        {
            switch (selected)
            {
                case true when orphaned:
                    return _orphanedSelectedRow;
                case true:
                    return _selectedRow;
                case false when orphaned && index % 2 == 0:
                    return _orphanedFirstRow;
                case false when orphaned && index % 2 == 1:
                    return _orphanedSecondRow;
                case false when index % 2 == 0:
                    return _firstRow;
                case false:
                    return _secondRow;
            }
        }

        #endregion

        public void Clear()
        {
            foreach (GameEventHolder holder in _events)
                DestroyImmediate(holder);
            _events.Clear();
            _selectedIndex = -1;
            _stackTraceScroll = _listenersScroll = _eventInfoScroll = Vector2.zero;
            ClearFilter();
        }

        public void ClearFilter()
        {
            _filtered.Clear();
            _filterIsDirty = true;
            Repaint();
        }

        public void RemoveAt(int index)
        {
            if (index < 0 || index >= _events.Count)
                return;
            GameEventHolder holder = _events[index];
            DestroyImmediate(holder);
            _events.RemoveAt(index);
            if (_selectedIndex > index)
            {
                _selectedIndex--;
            }
            else if (_selectedIndex == index)
            {
                _selectedIndex = -1;
                _stackTraceScroll = _listenersScroll = _eventInfoScroll = Vector2.zero;
            }
            ClearFilter();
        }

        private void OnGUI()
        {
            DrawToolbar();
            DrawBody();
            if (_selectedIndex >= 0 && _selectedIndex < _filtered.Count)
                DrawSelection();

            HandleCopyShortcut();
        }

        private bool MatchesFilter(GameEventHolder? holder)
        {
            if (holder == null)
                return false;
            if (string.IsNullOrWhiteSpace(_search) || holder.NiceName.Contains(_search, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            GUIContent clearContent = EditorGUIUtility.TrTextContent("Clear", "Clear all events.");
            Rect clearRect = GUILayoutUtility.GetRect(clearContent, EditorStyles.toolbarButton);
            if (GUI.Button(clearRect, clearContent, EditorStyles.toolbarButton))
                Clear();

            GUIContent dropdownContent = EditorGUIUtility.TrIconContent("icon dropdown");
            Rect dropdownRect = GUILayoutUtility.GetRect(dropdownContent, EditorStyles.toolbarButton);
            if (GUI.Button(dropdownRect, dropdownContent, EditorStyles.toolbarButton))
            {
                var menu = new GenericMenu();
                menu.AddItem(new GUIContent("Clear All"), false, Clear);
                menu.AddItem(new GUIContent("Clear Filtered"), false, () =>
                {
                    foreach (SerializedObject holderObj in _filtered)
                    {
                        int index = _events.IndexOf((GameEventHolder)holderObj.targetObject);
                        RemoveAt(index);
                    }
                });
                menu.AddItem(new GUIContent("Clear Selected"), false, () =>
                {
                    if (_selectedIndex >= 0)
                        RemoveAt(_selectedIndex);
                });
                menu.AddSeparator(string.Empty);
                menu.AddItem(new GUIContent("Clear On Play", "Clear all events when entering Play mode."), ClearOnPlay, () => ClearOnPlay = !ClearOnPlay);
                menu.AddItem(new GUIContent("Clear On Recompile", "Clear all events when recompiling scripts."), ClearOnRecompile, () => ClearOnRecompile = !ClearOnRecompile);
                menu.AddItem(new GUIContent("Clear On Scene Load", "Clear all events when a new scene is loaded while listening."), ClearOnInstanceLost, () => ClearOnInstanceLost = !ClearOnInstanceLost);
                menu.ShowAsContext();
            }

            EditorGUI.BeginChangeCheck();
            GUIContent pauseContent = EditorGUIUtility.TrTextContent("Event Pause", "Temporarily pause displaying new events.");
            bool newIsPaused = GUILayout.Toggle(IsPaused, pauseContent, EditorStyles.toolbarButton);
            if (EditorGUI.EndChangeCheck())
            {
                IsPaused = newIsPaused;
                if (!newIsPaused)
                    ClearFilter();
            }

            EditorGUI.BeginChangeCheck();
            bool newCollapse = GUILayout.Toggle(Collapse, EditorGUIUtility.TrTextContent("Collapse", "Collapse similar events into a single entry."), EditorStyles.toolbarButton);
            if (EditorGUI.EndChangeCheck())
            {
                Collapse = newCollapse;
                Repaint();
            }

            EditorGUI.BeginChangeCheck();
            bool newShowTimestamps = GUILayout.Toggle(ShowTimestamps, EditorGUIUtility.TrIconContent("UnityEditor.ProfilerWindow", "Show timestamps"), EditorStyles.toolbarButton);
            if (EditorGUI.EndChangeCheck())
            {
                ShowTimestamps = newShowTimestamps;
                Repaint();
            }

            // Static: show a simple listen toggle (only meaningful in play mode).
            if (!_isListening)
            {
                EditorGUI.BeginDisabledGroup(!EditorApplication.isPlaying);
                if (GUILayout.Button("Listen", EditorStyles.toolbarButton))
                    StartListening();
                EditorGUI.EndDisabledGroup();
            }

            GUILayout.FlexibleSpace();

            // Copy All/Selected button
            if (_filtered.Count > 0)
            {
                GUIContent copyContent = _selectedIndex >= 0 && _selectedIndex < _filtered.Count
                    ? EditorGUIUtility.TrTextContent("Copy Selected", "Copy the details of the selected event to the clipboard as JSON.")
                    : EditorGUIUtility.TrTextContent("Copy All", "Copy the details of all events to the clipboard as JSON.");
                if (GUILayout.Button(copyContent, EditorStyles.toolbarButton))
                {
                    if (_selectedIndex >= 0 && _selectedIndex < _filtered.Count)
                    {
                        var holder = (GameEventHolder)_filtered[_selectedIndex].targetObject;
                        CopyAsJson(holder);
                    }
                    else
                    {
                        var holders = _filtered.Select(so => (GameEventHolder)so.targetObject).ToArray();
                        CopyMultipleAsJson(holders);
                    }
                }
            }

            // Search bar
            EditorGUI.BeginChangeCheck();
            Rect searchRect = EditorGUILayout.GetControlRect(GUILayout.MinWidth(200));
            float oldWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 40f;
            searchRect = EditorGUI.PrefixLabel(searchRect, EditorGUIUtility.TrTextContent("Search", "Search for events by type name."), MiniHandleStyle);
            EditorGUIUtility.labelWidth = oldWidth;
            _search = EditorGUI.TextField(searchRect, _search, EditorStyles.toolbarSearchField);
            if (EditorGUI.EndChangeCheck())
            {
                _filterIsDirty = true;
                Repaint();
            }

            if (!string.IsNullOrWhiteSpace(_search))
            {
                Rect buttonRect = EditorGUILayout.GetControlRect(GUILayout.Width(20f));
                if (GUI.Button(buttonRect, EditorGUIUtility.TrIconContent("CrossIcon", "Clear search query."), CentreAlignedIconButtonStyle))
                {
                    _search = string.Empty;
                    GUIUtility.keyboardControl = 0;
                    _filterIsDirty = true;
                    Repaint();
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void PerformFilter()
        {
            _filtered.Clear();
            _filtered.Capacity = _events.Count;
            foreach (GameEventHolder holder in _events)
            {
                if (MatchesFilter(holder))
                    _filtered.Add(new SerializedObject(holder));
            }
            _filterIsDirty = false;
        }

        #region Main Body

        private int _lastDrawnCount = -1;

        private void DrawBody()
        {
            int allLogsLn = _events.Count;
            if (_filterIsDirty)
                PerformFilter();
            int filteredLn = _filtered.Count;

            GUILayout.Label(filteredLn != allLogsLn ? $"Filtered: {filteredLn:N0} / {allLogsLn:N0}" : $"Total: {allLogsLn:N0}", LeftAlignedGreyMiniLabelStyle);

            if (filteredLn == 0)
            {
                EditorGUILayout.BeginVertical();
                GUILayout.FlexibleSpace();

                string message = allLogsLn == 0 || string.IsNullOrWhiteSpace(_search)
                    ? "No events to display."
                    : "No events match the given search query. Try clearing or adjusting your query.";

                GUILayout.Label(message, EditorStyles.centeredGreyMiniLabel);
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndVertical();
                return;
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            for (int i = 0; i < _filtered.Count; i++)
            {
                const float BUTTON_WIDTH = 24f;
                const float OCCURRENCES_WIDTH = 60f;
                const float TYPE_BAR_WIDTH = 4f;

                SerializedObject holderObj = _filtered[i];
                var obj = (GameEventHolder)holderObj.targetObject;

                Rect line = EditorGUILayout.GetControlRect(GUILayout.Height(EditorGUIUtility.singleLineHeight), GUILayout.ExpandWidth(true));
                EditorGUI.DrawRect(new Rect(line.x, line.y, TYPE_BAR_WIDTH, line.height), obj.EventColour);
                line.xMin += TYPE_BAR_WIDTH;

                EditorGUI.DrawRect(line, GetRowColour(i, orphaned: false, selected: _selectedIndex == i));

                float rightMargin = 0f;
                if (obj.IsWeak)
                    rightMargin += BUTTON_WIDTH;
                if (obj.IsUnhandled)
                    rightMargin += BUTTON_WIDTH;
                if (obj.CanOpenInEditor)
                    rightMargin += BUTTON_WIDTH;
                if (obj.Times > 1)
                    rightMargin += OCCURRENCES_WIDTH;

                var labelRect = new Rect(line) { width = line.width - rightMargin };

                // Always allocate space for the delete button, even if it's not visible.
                var deleteRect = new Rect(line) { width = 20f };
                labelRect.x += deleteRect.width;
                labelRect.width -= deleteRect.width;

                // If the mouse is over the current line, draw a delete button on the left.
                if (_selectedIndex == i || line.Contains(Event.current.mousePosition))
                {
                    GUIContent deleteContent = EditorGUIUtility.TrIconContent("CrossIcon", "Delete");
                    if (GUI.Button(deleteRect, deleteContent, CentreAlignedIconButtonStyle))
                    {
                        RemoveAt(i);
                        i--;
                        continue;
                    }
                }

                if (ShowTimestamps)
                {
                    var timestampRect = new Rect(labelRect) { width = 100f };
                    DateTime timestampLocal = obj.TimestampLocal;
                    GUIContent timestampContent = EditorGUIUtility.TrTextContent(timestampLocal.ToString("HH:mm:ss"), timestampLocal.ToString("F"));
                    EditorGUI.LabelField(timestampRect, timestampContent, EditorStyles.centeredGreyMiniLabel);
                    labelRect.x += timestampRect.width;
                    labelRect.width -= timestampRect.width;
                }

                EditorGUI.LabelField(labelRect, obj.NiceName, ColouredLogStyle);

                float nextX = labelRect.xMax;

                if (obj.Times > 1)
                {
                    GUIContent occ = EditorGUIUtility.TrTextContent(obj.Times.ToString("N0"));
                    float occWd = CountBadgeStyle.CalcSize(occ).x;
                    const float JITTER_AVOIDANCE = 5f;
                    occWd = ((occWd + JITTER_AVOIDANCE - 1) / JITTER_AVOIDANCE) * JITTER_AVOIDANCE;
                    occWd = OCCURRENCES_WIDTH < occWd ? OCCURRENCES_WIDTH : occWd;
                    var occRc = new Rect(line) { x = nextX + OCCURRENCES_WIDTH - occWd, width = occWd };
                    EditorGUI.LabelField(occRc, occ, CountBadgeStyle);
                    nextX += OCCURRENCES_WIDTH;
                }

                if (obj.IsWeak)
                {
                    var buttonRect = new Rect(line) { x = nextX, width = BUTTON_WIDTH };
                    GUIContent buttonContent = EditorGUIUtility.TrIconContent("Profiler.GlobalIllumination", "From Network");
                    EditorGUI.LabelField(buttonRect, buttonContent, CentreAlignedIconButtonStyle);
                    nextX += BUTTON_WIDTH;
                }

                if (obj.IsUnhandled)
                {
                    var buttonRect = new Rect(line) { x = nextX, width = BUTTON_WIDTH };
                    GUIContent buttonContent = EditorGUIUtility.TrIconContent(@"animationvisibilitytoggleoff", "Unhandled");
                    EditorGUI.LabelField(buttonRect, buttonContent, CentreAlignedIconButtonStyle);
                    nextX += BUTTON_WIDTH;
                }

                if (obj.CanOpenInEditor)
                {
                    var buttonRect = new Rect(line) { x = nextX, width = BUTTON_WIDTH };
                    GUIContent buttonContent = EditorGUIUtility.TrIconContent("UnityEditor.ConsoleWindow", "Open in Editor");
                    if (GUI.Button(buttonRect, buttonContent, CentreAlignedIconButtonStyle))
                        obj.OpenInCodeEditor();
                    nextX += BUTTON_WIDTH;
                }

                if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && line.Contains(Event.current.mousePosition))
                {
                    _selectedIndex = i;
                    Event.current.Use();
                    Repaint();
                }
            }

            switch (Event.current.type)
            {
                case EventType.KeyDown when Event.current.keyCode is KeyCode.UpArrow:
                    _selectedIndex = _selectedIndex == -1 ? filteredLn - 1 : Mathf.Max(0, _selectedIndex - 1);
                    Event.current.Use();
                    GUI.ScrollTo(new Rect(0f, EditorGUIUtility.singleLineHeight * _selectedIndex, 0f, EditorGUIUtility.singleLineHeight));
                    Repaint();
                    break;
                case EventType.KeyDown when Event.current.keyCode is KeyCode.DownArrow:
                    _selectedIndex = _selectedIndex == -1 ? 0 : Mathf.Min(filteredLn - 1, _selectedIndex + 1);
                    Event.current.Use();
                    GUI.ScrollTo(new Rect(0f, EditorGUIUtility.singleLineHeight * _selectedIndex, 0f, EditorGUIUtility.singleLineHeight));
                    Repaint();
                    break;
                case EventType.Repaint when _lastDrawnCount != filteredLn:
                    _lastDrawnCount = filteredLn;
                    GUI.ScrollTo(new Rect(0f, float.MaxValue, 0f, 0f));
                    break;
            }

            EditorGUILayout.EndScrollView();
        }

        #endregion

        #region Selection Details

        [SerializeField] private bool _showStackTrace;
        [SerializeField] private Vector2 _stackTraceScroll;
        [SerializeField] private Vector2 _listenersScroll;
        [SerializeField] private Vector2 _eventInfoScroll;
        [SerializeField] private bool _showListeners;
        [SerializeField] private bool _showEventInfo;

        private void DrawSelection()
        {
            if (_selectedIndex < 0 || _selectedIndex >= _filtered.Count)
                return;

            SerializedObject holderObj = _filtered[_selectedIndex];
            var holder = (GameEventHolder)holderObj.targetObject;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            Rect topLine = EditorGUILayout.GetControlRect();
            const float BUTTON_WIDTH = 20f;
            Rect closeBtnRect = new Rect(topLine) { width = BUTTON_WIDTH };
            Rect prevBtnRect = new Rect(topLine) { x = topLine.x + BUTTON_WIDTH, width = BUTTON_WIDTH };
            Rect nextBtnRect = new Rect(topLine) { x = topLine.x + BUTTON_WIDTH * 2, width = BUTTON_WIDTH };
            Rect titleRect = new Rect(topLine) { x = topLine.x + BUTTON_WIDTH * 3 + EditorGUIUtility.standardVerticalSpacing, width = topLine.width - BUTTON_WIDTH * 4 - EditorGUIUtility.standardVerticalSpacing };
            Rect copyBtnRect = new Rect(topLine) { x = topLine.xMax - BUTTON_WIDTH, width = BUTTON_WIDTH };
            if (GUI.Button(closeBtnRect, EditorGUIUtility.TrIconContent("winbtn_win_close"), EditorStyles.toolbarButton))
            {
                _selectedIndex = -1;
                return;
            }
            EditorGUI.BeginDisabledGroup(_selectedIndex <= 0);
            if (GUI.Button(prevBtnRect, EditorGUIUtility.TrIconContent("tab_prev"), EditorStyles.toolbarButton))
                _selectedIndex--;
            EditorGUI.EndDisabledGroup();
            EditorGUI.BeginDisabledGroup(_selectedIndex >= _filtered.Count - 1);
            if (GUI.Button(nextBtnRect, EditorGUIUtility.TrIconContent("tab_next"), EditorStyles.toolbarButton))
                _selectedIndex++;
            EditorGUI.EndDisabledGroup();
            EditorGUI.LabelField(titleRect, EditorGUIUtility.TrTextContent($"Details - #{_selectedIndex + 1} of {_filtered.Count}"), EditorStyles.boldLabel);
            if (GUI.Button(copyBtnRect, EditorGUIUtility.TrIconContent("Clipboard", "Copy event details to clipboard."), EditorStyles.toolbarButton))
            {
                CopyAsJson(holder);
            }

            EditorGUILayout.LabelField("Event Type", holder.NiceName, MiniColouredLogStyle);
            EditorGUILayout.LabelField("From Network", holder.IsWeak.ToString(), EditorStyles.miniLabel);
            EditorGUILayout.LabelField("Occurrences", holder.Times.ToString("N0"), EditorStyles.miniLabel);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Timestamp (Local)", holder.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss"), EditorStyles.miniLabel);
            EditorGUILayout.LabelField("Timestamp (UTC)", holder.TimestampUTC.ToString("yyyy-MM-dd HH:mm:ss"), EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();

            if (holder.ProvidesStackTrace)
            {
                Rect showStackTraceRect = EditorGUILayout.GetControlRect();
                _showStackTrace = EditorGUI.Foldout(showStackTraceRect, _showStackTrace, EditorGUIUtility.TrTextContent("Stack Trace", "The stack trace of the log entry."), true);
                var e = Event.current;
                if (e.type == EventType.MouseDown && e.button == 1 && showStackTraceRect.Contains(e.mousePosition))
                {
                    GenericMenu menu = new GenericMenu();
                    menu.AddItem(new GUIContent("Copy Stack Trace to Clipboard"), false, () =>
                    {
                        GUIUtility.systemCopyBuffer = holder.StackTrace;
                    });
                    menu.ShowAsContext();
                    e.Use();
                }
                if (_showStackTrace)
                {
                    _stackTraceScroll = EditorGUILayout.BeginScrollView(_stackTraceScroll);
                    if (holder.StackTraceObj is { } trace)
                    {
                        StackFrame[]? frames = trace.GetFrames();
                        if (frames is null)
                        {
                            EditorGUILayout.LabelField("No stack trace frames available.");
                        }
                        else
                        {
                            int i = 0;
                            foreach (StackFrame frame in frames)
                            {
                                if (i > 0)
                                    DrawHorizontalLine();
                                DrawFrameInfo(frame, i++);
                            }
                        }
                    }
                    else
                    {
                        foreach (string line in holder.StackTrace.Split('\n'))
                            EditorGUILayout.SelectableLabel(line, EditorStyles.wordWrappedMiniLabel);
                    }
                    EditorGUILayout.EndScrollView();
                }
            }

            if (holder.HasListeners)
            {
                int ln = holder.Listeners.Count;
                _showListeners = EditorGUILayout.Foldout(_showListeners, EditorGUIUtility.TrTextContent($"Listeners ({ln:N0})", "The methods that are listening for this event."), true);
                if (_showListeners)
                {
                    _listenersScroll = EditorGUILayout.BeginScrollView(_listenersScroll);
                    for (int i = 0; i < ln; i++)
                    {
                        MethodBase listener = holder.Listeners[i];
                        EditorGUILayout.LabelField($"[{i+1:N0}/{ln:N0}]", GetMethodSignature(listener), EditorStyles.miniLabel);
                    }
                    EditorGUILayout.EndScrollView();
                }
            }

            SerializedProperty eventProp = holderObj.FindProperty(nameof(GameEventHolder.GameEvent));
            if (eventProp.hasVisibleChildren)
            {
                Rect showEventInfoRect = EditorGUILayout.GetControlRect();
                _showEventInfo = EditorGUI.Foldout(showEventInfoRect, _showEventInfo, EditorGUIUtility.TrTextContent("Event Info", "The properties of the event.\n\nNote: Some properties may be hidden or read-only. Only those supported by Unity's serialization system will be displayed."), true);
                var e = Event.current;
                if (e.type == EventType.MouseDown && e.button == 1 && showEventInfoRect.Contains(e.mousePosition))
                {
                    GenericMenu menu = new GenericMenu();
                    menu.AddItem(new GUIContent("Copy Event Info as JSON"), false, () =>
                    {
                        holderObj.Update();
                        string json = JsonUtility.ToJson(holder, true);
                        GUIUtility.systemCopyBuffer = json;
                    });
                    menu.ShowAsContext();
                    e.Use();
                }
                if (_showEventInfo)
                {
                    _eventInfoScroll = EditorGUILayout.BeginScrollView(_eventInfoScroll);
                    SerializedProperty iterator = eventProp.Copy();
                    bool enterChildren = true; // Indicates whether to enter the children of the next property

                    while (iterator.NextVisible(enterChildren))
                    {
                        if (iterator.depth == eventProp.depth + 1)
                        {
                            using (new EditorGUI.DisabledScope(true))
                                EditorGUILayout.PropertyField(iterator, true);
                            enterChildren = false; // Do not enter children of this property, only iterate its siblings
                        }
                        else if (iterator.depth <= eventProp.depth)
                        {
                            break; // Break out of the loop if we've moved beyond the children of the original property
                        }
                    }
                    EditorGUILayout.EndScrollView();
                }
            }

            if (holder.CanOpenInEditor && GUILayout.Button("Open in Editor", EditorStyles.toolbarButton))
                holder.OpenInCodeEditor();

            EditorGUILayout.EndVertical();
        }

        public static void DrawHorizontalLine()
        {
            EditorGUILayout.Separator();
            Rect rect = EditorGUILayout.GetControlRect(false, 1);
            const float A = 0.3f;
            EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin ? new Color(0.12f, 0.12f, 0.12f, A) : new Color(0.6f, 0.6f, 0.6f, A));
            EditorGUILayout.Separator();
        }

        public static string GetMethodName(MethodBase method)
        {
            StringBuilder sb = new();
            if (method is MethodInfo info)
                sb.Append(GetTypeName(info.ReturnType)).Append(' ');

            if (method.DeclaringType is { } declaringType)
                sb.Append(declaringType.FullName).Append('.');

            sb.Append(method.Name);

            if (method.IsGenericMethod)
            {
                sb.Append('<');
                Type[] genericArguments = method.GetGenericArguments();
                for (int i = 0; i < genericArguments.Length; i++)
                {
                    if (i > 0)
                        sb.Append(", ");
                    sb.Append(genericArguments[i].Name);
                }
                sb.Append('>');
            }

            sb.Append('(');
            ParameterInfo[] parameters = method.GetParameters();
            bool first = true;
            foreach (ParameterInfo parameter in parameters)
            {
                if (first) first = false;
                else sb.Append(", ");
                AppendParameter(sb, parameter);
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static void AppendParameter(StringBuilder sb, ParameterInfo parameter)
        {
            if (parameter.ParameterType.IsByRef)
                sb.Append("ref ");
            sb.Append(GetTypeName(parameter.ParameterType)).Append(' ').Append(parameter.Name);
        }

        private static string GetTypeName(Type type)
        {
            if (type == typeof(void))
                return "void";

            TypeCode typeCode = Type.GetTypeCode(type);
            return typeCode switch
            {
                TypeCode.Boolean => "bool",
                TypeCode.Byte => "byte",
                TypeCode.Char => "char",
                TypeCode.DateTime => "DateTime",
                TypeCode.DBNull => "DBNull",
                TypeCode.Decimal => "decimal",
                TypeCode.Double => "double",
                TypeCode.Empty => "",
                TypeCode.Int16 => "short",
                TypeCode.Int32 => "int",
                TypeCode.Int64 => "long",
                TypeCode.SByte => "sbyte",
                TypeCode.Single => "float",
                TypeCode.String => "string",
                TypeCode.UInt16 => "ushort",
                TypeCode.UInt32 => "uint",
                TypeCode.UInt64 => "ulong",
                _ => GetGenericTypeName(type)
            };
        }

        private static string GetGenericTypeName(Type type)
        {
            if (type.IsGenericType)
            {
                string name = type.Name;
                int index = name.IndexOf('`');
                if (index > 0)
                    name = name[..index];
                return name + "<" + string.Join(", ", type.GetGenericArguments().Select(GetTypeName)) + ">";
            }
            return type.Name;
        }

        public static void DrawFrameInfo(StackFrame frame, int index)
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(index.ToString("N0"), EditorStyles.boldLabel, GUILayout.Width(20f));

            EditorGUILayout.BeginVertical();

            MethodBase? method = frame.GetMethod();
            EditorGUILayout.SelectableLabel(method is not null ? GetMethodName(method) : frame.ToString(), EditorStyles.wordWrappedMiniLabel);

            string? fileName = frame.GetFileName();
            if (fileName is not null)
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space(20f);
                EditorGUILayout.LabelField("in", EditorStyles.whiteLabel, GUILayout.Width(20f));
                int lineNumber = frame.GetFileLineNumber();
                int columnNumber = frame.GetFileColumnNumber();
                string location = columnNumber > 0
                    ? $"{fileName} ({lineNumber}, {columnNumber})"
                    : lineNumber > 0
                        ? $"{fileName} ({lineNumber})"
                        : fileName;

                if (EditorGUILayout.LinkButton(location))
                    OpenInCodeEditor(fileName, lineNumber, columnNumber);

                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();
        }

        void HandleCopyShortcut()
        {
            if (_selectedIndex < 0 || _selectedIndex >= _filtered.Count)
                return;

            if (EditorGUIUtility.editingTextField)
                return; // Don't steal Ctrl+C from the search field / any text field.

            Event e = Event.current;

            if (e is { type: EventType.ValidateCommand, commandName: "Copy" })
            {
                e.Use();
                return;
            }

            if (e is { type: EventType.ExecuteCommand, commandName: "Copy" })
            {
                var holder = (GameEventHolder)_filtered[_selectedIndex].targetObject;
                CopyAsJson(holder);
                e.Use();
            }
        }

        static void CopyAsJson(GameEventHolder holder)
        {
            Debug.Log($"Copied event '{holder.NiceName}' to clipboard as JSON.");
            string json = JsonUtility.ToJson(holder, true);
            GUIUtility.systemCopyBuffer = json;
        }

        static void CopyMultipleAsJson(IReadOnlyCollection<GameEventHolder> holders)
        {
            if (holders.Count == 0)
                return;
            if (holders.Count == 1)
            {
                CopyAsJson(holders.First());
                return;
            }

            Debug.Log($"Copied {holders.Count} events to clipboard as combined JSON.");
            string[] jsons = holders.Select(holder => JsonUtility.ToJson(holder, true)).ToArray();
            const int INDENT_SIZE = 2;
            string combinedJson = "[\n" + string.Join(",\n", jsons.Select(json => string.Join("\n", json.Split('\n').Select(line => new string(' ', INDENT_SIZE) + line)))) + "\n]";
            GUIUtility.systemCopyBuffer = combinedJson;
        }

        private static string GetMethodSignature(MethodBase method)
        {
            switch (method)
            {
                case MethodInfo mi:
                {
                    Type returnType = mi.ReturnType;
                    string returnTypeName = returnType.CSharpName();

                    Type? declaringType = mi.DeclaringType;
                    string methodName = declaringType is null
                        ? mi.CSharpName()
                        : $"{declaringType.CSharpName()}.{mi.CSharpName()}";

                    string parameters = string.Join(", ", mi.GetParameters().Select(p => $"{p.ParameterType.CSharpName()} {p.Name}"));
                    return $"{returnTypeName} {methodName}({parameters})";
                }
                case ConstructorInfo ci:
                {
                    Type? declaringType = ci.DeclaringType;
                    string constructorName = declaringType is null
                        ? ci.CSharpName()
                        : $"{declaringType.CSharpName()}.{ci.CSharpName()}";

                    string constructorParameters = string.Join(", ", ci.GetParameters().Select(p => $"{p.ParameterType.CSharpName()} {p.Name}"));
                    return $"new {constructorName}({constructorParameters})";
                }
                default:
                    return method.CSharpName();
            }
        }

        #endregion

        void ISerializationCallbackReceiver.OnBeforeSerialize() { }

        void ISerializationCallbackReceiver.OnAfterDeserialize()
        {
            int oldCount = _events.Count;
            _events.RemoveAll(e => e == null);
            if (oldCount != _events.Count)
            {
                _filtered.Clear();
                _filterIsDirty = true;
            }
        }
    }
}
