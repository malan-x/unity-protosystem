// Packages/com.protosystem.core/Editor/Publishing/BuildPublisherWindow.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEditor;
using UnityEditor.Build.Reporting;

namespace ProtoSystem.Publishing.Editor
{
    public class BuildPublisherWindow : EditorWindow
    {
        #region Enums & Constants
        
        private enum PlatformTab { Steam, Itch, Epic, GOG }
        
        private const string STEAMWORKS_BUILDS_URL = "https://partner.steamgames.com/apps/builds/";
        private const string STEAMWORKS_DEPOTS_URL = "https://partner.steamgames.com/apps/depots/";
        private const string STEAM_HELP_URL = "https://partner.steamgames.com/doc/sdk/uploading";
        
        #endregion

        #region State
        
        private PlatformTab _currentTab = PlatformTab.Steam;
        
        // Configs
        private PublishingConfig _mainConfig;
        private SteamConfig _steamConfig;
        private PatchNotesData _patchNotesData;
        private CommitTagConfig _tagConfig;

        // UI State
        private Vector2 _scrollPos;
        private Vector2 _historyScrollPos;
        private bool _foldoutPlatform = true;
        private bool _foldoutSteamSetup = false;
        private bool _foldoutBuild = true;
        private bool _foldoutPatchNotes = true;
        private bool _foldoutGit = true;
        private bool _foldoutHistory = false;
        private bool _foldoutCheats = false;

        // Cheats
        private string _cheatPassword;
        private bool _cheatsEnabled;
        private bool _cheatsLoaded;

        // Build settings
        private int _selectedDepotIndex;
        private int _selectedBranchIndex;
        private string _buildDescription = "";
        private bool _autoVersionInDescription = true;

        // Patch notes
        private int _selectedTemplateIndex;
        private PatchNotesEntry _currentEntry;
        private bool _showBBCodePreview;
        private Vector2 _notesScrollPos;
        private Vector2 _bbcodeScrollPos;
        private float _notesWidth;
        private float _bbcodeWidth;

        // Без переноса GUILayout растягивает TextArea по самой длинной строке, и вместе с ним всё окно.
        [NonSerialized] private GUIStyle _wrappedTextArea;
        private GUIStyle WrappedTextArea => _wrappedTextArea ??= new GUIStyle(EditorStyles.textArea) { wordWrap = true };
        private static readonly GUIContent s_measureContent = new GUIContent();

        /// <summary>
        /// Многострочное поле с переносом строк и своей вертикальной прокруткой. Высота — по тексту, в пределах [min, max].
        /// Прокрутка GUILayout не растёт по содержимому и при фиксированной высоте не видит перенесённый текст
        /// (полосы нет, хвост обрезан), поэтому прямоугольники считаем сами. Ширина поля известна только в Repaint —
        /// берём её из прошлого кадра, чтобы высота в Layout и Repaint совпадала.
        /// </summary>
        private string WrappedScrollArea(string text, ref Vector2 scroll, ref float lastWidth, float min, float max)
        {
            text ??= "";
            s_measureContent.text = text;
            var style = WrappedTextArea;

            float width = lastWidth > 1f ? lastWidth : Mathf.Max(100f, position.width - 60f);
            float fullHeight = style.CalcHeight(s_measureContent, width);
            float viewHeight = Mathf.Clamp(fullHeight, min, max);

            Rect view = EditorGUILayout.GetControlRect(false, viewHeight);
            if (Event.current.type == EventType.Repaint) lastWidth = view.width;

            bool needsBar = fullHeight > viewHeight;
            float barWidth = Mathf.Max(13f, GUI.skin.verticalScrollbar.fixedWidth);
            float innerWidth = needsBar ? view.width - barWidth : view.width;
            float innerHeight = Mathf.Max(style.CalcHeight(s_measureContent, innerWidth), viewHeight);

            scroll = GUI.BeginScrollView(view, scroll, new Rect(0, 0, innerWidth, innerHeight),
                false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            string result = EditorGUI.TextArea(new Rect(0, 0, innerWidth, innerHeight), text, style);
            GUI.EndScrollView();
            return result;
        }

        // Git
        private bool _createGitTag = true;
        private bool _pushGitTag = true;

        // Status
        private string _statusMessage = "Ready";
        private Color _statusColor = Color.green;
        private bool _isProcessing;

        // Живой лог SteamCMD (последние строки) — виден под статус-баром
        private const int LiveLogMaxLines = 8;
        private readonly List<string> _liveLog = new List<string>();

        // SDK Search
        private List<SDKSearchResult> _steamCmdResults;
        private bool _isSearchingSteamCmd;
        private string _searchProgress = "";

        #endregion

        #region Cached Data (updated only on changes)
        
        private class CachedData
        {
            // Git
            public string currentBranch;
            public string lastTag;
            public int commitCount;
            public List<GitCommitInfo> recentCommits;
            public bool gitAvailable;
            public bool isGitRepo;
            
            // Steam
            public bool steamConfigValid;
            public string steamConfigError;
            public string[] branchNames;
            public string[] depotNames;
            public bool hasSteamPassword;
            
            // Patch notes
            public string[] templateNames;
            public string historyInfo;
            
            // Validation (cached)
            public List<string> buildIssues = new List<string>();
            public List<string> uploadIssues = new List<string>();
            
            // Timestamps
            public double lastGitRefresh;
            public double lastSteamRefresh;
            public double lastValidationRefresh;
        }
        
        private CachedData _cache = new CachedData();
        private const double CACHE_REFRESH_INTERVAL = 5.0; // seconds
        
        #endregion

        [MenuItem("ProtoSystem/Publishing/Build Publisher", priority = 100)]
        public static void ShowWindow()
        {
            var window = GetWindow<BuildPublisherWindow>("Build Publisher");
            window.minSize = new Vector2(600, 750);
            window.Show();
        }

        private void OnEnable()
        {
            LoadConfigs();
            RefreshAllCache(force: true);
            LoadCurrentEntry();
        }

        private void OnFocus()
        {
            RefreshAllCache(force: false);
        }

        #region Config Loading
        
        private void LoadConfigs()
        {
            _mainConfig = FindAssetOfType<PublishingConfig>();
            _steamConfig = FindAssetOfType<SteamConfig>();
            _patchNotesData = FindAssetOfType<PatchNotesData>();
            _tagConfig = FindAssetOfType<CommitTagConfig>();

            if (_mainConfig != null)
            {
                _steamConfig = _mainConfig.steamConfig ?? _steamConfig;
                _patchNotesData = _mainConfig.patchNotesData ?? _patchNotesData;
                _createGitTag = _mainConfig.createGitTag;
                _pushGitTag = _mainConfig.pushGitTag;
            }

            if (_patchNotesData != null)
            {
                _tagConfig = _patchNotesData.tagConfig ?? _tagConfig;
            }
        }

        private T FindAssetOfType<T>() where T : UnityEngine.Object
        {
            var guids = AssetDatabase.FindAssets($"t:{typeof(T).Name}");
            if (guids.Length > 0)
            {
                return AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guids[0]));
            }
            return null;
        }

        private void LoadCurrentEntry()
        {
            if (_patchNotesData != null)
            {
                _currentEntry = _patchNotesData.GetOrCreateCurrent();
                EditorUtility.SetDirty(_patchNotesData);
            }
        }

        #endregion

        #region Cache Management
        
        private void RefreshAllCache(bool force)
        {
            var now = EditorApplication.timeSinceStartup;

            if (force || now - _cache.lastGitRefresh > CACHE_REFRESH_INTERVAL)
            {
                RefreshGitCache();
                _cache.lastGitRefresh = now;
            }

            if (force || now - _cache.lastSteamRefresh > CACHE_REFRESH_INTERVAL)
            {
                RefreshSteamCache();
                _cache.lastSteamRefresh = now;
            }

            if (force || now - _cache.lastValidationRefresh > CACHE_REFRESH_INTERVAL)
            {
                RefreshValidationCache();
                _cache.lastValidationRefresh = now;
            }

            RefreshPatchNotesCache();
        }

        private void RefreshValidationCache()
        {
            _cache.buildIssues = ValidateBuildSetupInternal();
            _cache.uploadIssues = ValidateUploadSetupInternal();
        }

        private void RefreshGitCache()
        {
            _cache.gitAvailable = GitIntegration.IsGitAvailable();
            _cache.isGitRepo = _cache.gitAvailable && GitIntegration.IsGitRepository();
            
            if (!_cache.isGitRepo)
            {
                _cache.currentBranch = "Not a Git repository";
                _cache.recentCommits = new List<GitCommitInfo>();
                _cache.commitCount = 0;
                return;
            }

            _cache.currentBranch = GitIntegration.GetCurrentBranch();
            _cache.lastTag = GitIntegration.GetLastTag();
            
            var lastProcessedCommit = GetLastProcessedCommitHash();
            if (!string.IsNullOrEmpty(lastProcessedCommit))
            {
                _cache.recentCommits = GitIntegration.GetCommits($"{lastProcessedCommit}..HEAD");
            }
            else if (!string.IsNullOrEmpty(_cache.lastTag))
            {
                _cache.recentCommits = GitIntegration.GetCommitsSinceTag(_cache.lastTag);
            }
            else
            {
                _cache.recentCommits = GitIntegration.GetCommits("HEAD~50..HEAD", 50);
            }
            
            _cache.commitCount = _cache.recentCommits?.Count ?? 0;
        }

        private void RefreshSteamCache()
        {
            if (_steamConfig == null)
            {
                _cache.steamConfigValid = false;
                _cache.steamConfigError = "No config";
                _cache.branchNames = new string[0];
                _cache.depotNames = new string[0];
                return;
            }

            _steamConfig.MigrateIfNeeded();
            _cache.steamConfigValid = _steamConfig.Validate(out _cache.steamConfigError);

            var target = _steamConfig.ActiveTarget;
            _cache.branchNames = target?.branches?.Select(b => b.name).ToArray() ?? new string[0];

            var depots = target?.depotConfig?.GetEnabledDepots();
            _cache.depotNames = depots?.Select(d => $"{d.displayName} ({d.depotId})").ToArray() ?? new string[0];

            _cache.hasSteamPassword = SecureCredentials.HasPassword("steam", _steamConfig.username ?? "");
        }

        private void RefreshPatchNotesCache()
        {
            _cache.templateNames = _patchNotesData?.templates?.Select(t => t.name).ToArray() ?? new string[0];
            
            var entryCount = _patchNotesData?.entries?.Count ?? 0;
            _cache.historyInfo = $"History ({entryCount} versions)";
        }

        private string GetLastProcessedCommitHash()
        {
            if (_patchNotesData?.entries == null) return null;

            foreach (var entry in _patchNotesData.entries)
            {
                if (entry.commitHashes?.Count > 0)
                    return entry.commitHashes[0];
            }
            return null;
        }

        #endregion

        #region GUI

        private void OnGUI()
        {
            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);

            DrawHeader();
            DrawPlatformTabs();
            
            EditorGUILayout.Space(10);

            switch (_currentTab)
            {
                case PlatformTab.Steam:
                    DrawSteamTab();
                    break;
                default:
                    DrawNotImplementedTab();
                    break;
            }

            EditorGUILayout.Space(10);
            DrawCheatsSection();

            EditorGUILayout.Space(10);
            DrawPatchNotesSection();

            EditorGUILayout.Space(10);
            DrawHistorySection();

            EditorGUILayout.Space(10);
            DrawGitSection();

            EditorGUILayout.Space(10);
            DrawActionButtons();

            EditorGUILayout.Space(10);
            DrawStatusBar();

            EditorGUILayout.EndScrollView();
        }

        private void DrawHeader()
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Build Publisher", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            
            if (GUILayout.Button("Refresh", GUILayout.Width(70)))
            {
                LoadConfigs();
                RefreshAllCache(force: true);
                LoadCurrentEntry();
                Repaint();
            }
            
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.Space(5);
        }

        private void DrawPlatformTabs()
        {
            EditorGUILayout.BeginHorizontal();

            var tabs = new[] { "Steam", "itch.io", "Epic", "GOG" };
            var icons = new[] { "●", "○", "○", "○" };

            for (int i = 0; i < tabs.Length; i++)
            {
                var selected = _currentTab == (PlatformTab)i;
                GUI.backgroundColor = selected ? new Color(0.7f, 0.9f, 1f) : Color.white;
                
                if (GUILayout.Button($"{icons[i]} {tabs[i]}", EditorStyles.toolbarButton, GUILayout.Height(25)))
                {
                    _currentTab = (PlatformTab)i;
                }
            }
            
            GUI.backgroundColor = Color.white;
            EditorGUILayout.EndHorizontal();
        }

        #endregion

        #region Steam Tab

        private void DrawSteamTab()
        {
            var activeTarget = _steamConfig?.ActiveTarget;
            var activeAppId = activeTarget?.appId ?? "";

            // Quick actions bar
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);

            GUI.enabled = !string.IsNullOrEmpty(activeAppId);
            if (GUILayout.Button("📂 Open Steamworks Builds", GUILayout.Height(24)))
            {
                Application.OpenURL(STEAMWORKS_BUILDS_URL + activeAppId);
            }
            if (GUILayout.Button("📋 Open Depots", GUILayout.Height(24)))
            {
                Application.OpenURL(STEAMWORKS_DEPOTS_URL + activeAppId);
            }
            GUI.enabled = true;

            if (GUILayout.Button("❓ Help", GUILayout.Width(50), GUILayout.Height(24)))
            {
                Application.OpenURL(STEAM_HELP_URL);
            }

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(5);

            // Config selection
            _foldoutPlatform = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutPlatform, "Steam Config");

            if (_foldoutPlatform)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Config asset
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Config:", GUILayout.Width(50));

                var newConfig = (SteamConfig)EditorGUILayout.ObjectField(_steamConfig, typeof(SteamConfig), false);
                if (newConfig != _steamConfig)
                {
                    _steamConfig = newConfig;
                    RefreshSteamCache();
                }

                if (GUILayout.Button("New", GUILayout.Width(45)))
                {
                    CreateNewSteamConfig();
                }
                EditorGUILayout.EndHorizontal();

                if (_steamConfig != null)
                {
                    EditorGUILayout.Space(5);

                    // Status
                    var statusColor = _cache.steamConfigValid ? Color.green : Color.red;
                    var statusIcon = _cache.steamConfigValid ? "✓" : "✗";
                    GUI.contentColor = statusColor;
                    EditorGUILayout.LabelField($"{statusIcon} {(_cache.steamConfigValid ? "Ready to upload" : _cache.steamConfigError)}");
                    GUI.contentColor = Color.white;

                    EditorGUILayout.Space(5);

                    // Build Target toolbar
                    DrawBuildTargetToolbar();

                    // Quick settings (always visible)
                    if (_cache.branchNames.Length > 0)
                    {
                        _selectedBranchIndex = Mathf.Clamp(_selectedBranchIndex, 0, _cache.branchNames.Length - 1);
                        _selectedBranchIndex = EditorGUILayout.Popup("Branch:", _selectedBranchIndex, _cache.branchNames);
                    }

                    if (_cache.depotNames.Length > 0)
                    {
                        _selectedDepotIndex = Mathf.Clamp(_selectedDepotIndex, 0, _cache.depotNames.Length - 1);
                        _selectedDepotIndex = EditorGUILayout.Popup("Depot:", _selectedDepotIndex, _cache.depotNames);
                    }
                }

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();

            // Setup panel (expandable)
            DrawSteamSetupPanel();

            // Build Settings
            DrawBuildSettingsPanel();
        }

        private void DrawBuildTargetToolbar()
        {
            var enabledTargets = _steamConfig.GetEnabledTargets();
            if (enabledTargets.Count == 0) return;

            // Always show target, even with 1 target — so user sees where upload goes
            if (enabledTargets.Count == 1)
            {
                var t = enabledTargets[0];
                var label = $"{t.targetType}";
                if (!string.IsNullOrEmpty(t.appId)) label += $" (App {t.appId})";
                EditorGUILayout.LabelField("Target:", label, EditorStyles.miniLabel);
                return;
            }

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Target:", GUILayout.Width(50));

            foreach (var target in enabledTargets)
            {
                var isActive = _steamConfig.activeBuildTarget == target.targetType;
                var style = isActive ? new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold } : GUI.skin.button;

                if (isActive)
                {
                    var oldColor = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(0.5f, 0.8f, 1f);
                    if (GUILayout.Button(target.ShortName, style, GUILayout.Height(22)))
                    {
                        // Already active
                    }
                    GUI.backgroundColor = oldColor;
                }
                else
                {
                    if (GUILayout.Button(target.ShortName, style, GUILayout.Height(22)))
                    {
                        _steamConfig.activeBuildTarget = target.targetType;
                        _selectedBranchIndex = 0;
                        _selectedDepotIndex = 0;
                        EditorUtility.SetDirty(_steamConfig);
                        RefreshSteamCache();
                    }
                }
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.Space(3);
        }

        private void DrawBuildTargetsSetup()
        {
            EditorGUILayout.LabelField("Build Targets", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Main — основная игра. Playtest и Demo — отдельные приложения в Steam " +
                "со своими App ID и депотами. Добавьте нужные targets и укажите App ID из Steamworks.",
                MessageType.Info);

            _steamConfig.MigrateIfNeeded();

            for (int i = 0; i < _steamConfig.buildTargets.Count; i++)
            {
                var target = _steamConfig.buildTargets[i];

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Header
                EditorGUILayout.BeginHorizontal();
                target.enabled = EditorGUILayout.Toggle(target.enabled, GUILayout.Width(20));

                var headerLabel = string.IsNullOrEmpty(target.appId)
                    ? $"{target.targetType}"
                    : $"{target.targetType} (App ID: {target.appId})";
                EditorGUILayout.LabelField(headerLabel, EditorStyles.boldLabel);

                GUILayout.FlexibleSpace();

                // Don't allow removing the last target
                if (_steamConfig.buildTargets.Count > 1)
                {
                    if (GUILayout.Button("X", GUILayout.Width(20), GUILayout.Height(18)))
                    {
                        _steamConfig.buildTargets.RemoveAt(i);
                        EditorUtility.SetDirty(_steamConfig);
                        RefreshSteamCache();
                        GUIUtility.ExitGUI();
                        return;
                    }
                }

                EditorGUILayout.EndHorizontal();

                if (!target.enabled)
                {
                    EditorGUILayout.LabelField("Target отключён. Включите галочку для настройки.", EditorStyles.miniLabel);
                }

                GUI.enabled = target.enabled;

                // App ID
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(new GUIContent("App ID *",
                    "Числовой ID приложения из Steamworks Partner Site.\n" +
                    "Main: ID основной игры\n" +
                    "Playtest: отдельный ID из раздела Playtest\n" +
                    "Demo: отдельный ID демо-версии"),
                    GUILayout.Width(120));
                target.appId = EditorGUILayout.TextField(target.appId);
                if (GUILayout.Button("?", GUILayout.Width(20)))
                {
                    Application.OpenURL("https://partner.steamgames.com/apps");
                }
                EditorGUILayout.EndHorizontal();

                // App Name
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(new GUIContent("App Name",
                    "Название для отображения в этом окне (необязательно)"),
                    GUILayout.Width(120));
                target.appName = EditorGUILayout.TextField(target.appName);
                EditorGUILayout.EndHorizontal();

                // Depot Config reference — allows sharing between targets
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(new GUIContent("Depot Config",
                    "Конфигурация депо для этого target.\n" +
                    "Можно использовать один и тот же DepotConfig для Main и Playtest,\n" +
                    "если они используют общее хранилище файлов."),
                    GUILayout.Width(120));
                target.depotConfig = (DepotConfig)EditorGUILayout.ObjectField(
                    target.depotConfig, typeof(DepotConfig), false);
                EditorGUILayout.EndHorizontal();

                if (target.enabled && target.depotConfig == null && !string.IsNullOrEmpty(target.appId))
                {
                    EditorGUILayout.HelpBox(
                        "Укажите Depot Config или создайте новый в секции Depots ниже (при активном target).\n" +
                        "Совет: можно назначить один Depot Config на Main и Playtest для общего хранилища.",
                        MessageType.Info);
                }

                GUI.enabled = true;

                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(2);
            }

            // Add target button
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            // Determine which target types are missing
            var existingTypes = new HashSet<SteamBuildTargetType>(_steamConfig.buildTargets.Select(t => t.targetType));

            if (!existingTypes.Contains(SteamBuildTargetType.Playtest))
            {
                if (GUILayout.Button(new GUIContent("+ Playtest",
                    "Добавить Playtest — бесплатный тестовый доступ к игре (отдельный App ID в Steamworks)"),
                    GUILayout.Width(90)))
                {
                    _steamConfig.buildTargets.Add(new SteamAppTarget
                    {
                        targetType = SteamBuildTargetType.Playtest,
                        enabled = true
                    });
                    EditorUtility.SetDirty(_steamConfig);
                    RefreshSteamCache();
                }
            }

            if (!existingTypes.Contains(SteamBuildTargetType.Demo))
            {
                if (GUILayout.Button(new GUIContent("+ Demo",
                    "Добавить Demo — демо-версия игры (отдельный App ID в Steamworks)"),
                    GUILayout.Width(80)))
                {
                    _steamConfig.buildTargets.Add(new SteamAppTarget
                    {
                        targetType = SteamBuildTargetType.Demo,
                        enabled = true
                    });
                    EditorUtility.SetDirty(_steamConfig);
                    RefreshSteamCache();
                }
            }

            EditorGUILayout.EndHorizontal();
        }

        private void DrawSteamSetupPanel()
        {
            _foldoutSteamSetup = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutSteamSetup, 
                "⚙️ Steam Setup (Click to configure)");

            if (_foldoutSteamSetup)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                if (_steamConfig == null)
                {
                    EditorGUILayout.HelpBox("Create Steam Config first", MessageType.Warning);
                    if (GUILayout.Button("Create Steam Config"))
                    {
                        CreateNewSteamConfig();
                    }
                }
                else
                {
                    EditorGUI.BeginChangeCheck();

                    // Build Targets section
                    DrawBuildTargetsSetup();

                    EditorGUILayout.Space(10);
                    EditorGUILayout.LabelField("Account", EditorStyles.boldLabel);
                    EditorGUILayout.HelpBox(
                        "Аккаунт Steam с правами на загрузку билдов. Общий для всех targets. " +
                        "Рекомендуется создать отдельный аккаунт для CI/CD.",
                        MessageType.None);

                    // Username
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(new GUIContent("Username *",
                        "Логин Steam-аккаунта с правами Steamworks (Edit App Metadata, Publish).\n" +
                        "Найти: partner.steamgames.com → Users & Permissions"),
                        GUILayout.Width(120));
                    _steamConfig.username = EditorGUILayout.TextField(_steamConfig.username);
                    EditorGUILayout.EndHorizontal();

                    // Password
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(new GUIContent("Password", 
                        "⚠️ Stored in EditorPrefs (not secure!).\nUse account without valuable items."), 
                        GUILayout.Width(120));

                    var passStatus = _cache.hasSteamPassword ? "✓ Saved" : "Not set";
                    EditorGUILayout.LabelField(passStatus, GUILayout.Width(80));

                    if (GUILayout.Button(_cache.hasSteamPassword ? "Change" : "Set", GUILayout.Width(90)))
                    {
                        ShowPasswordDialog();
                    }

                    var canCheckAuth = !_isProcessing &&
                                      _steamConfig != null &&
                                      !string.IsNullOrEmpty(_steamConfig.username) &&
                                      _cache.hasSteamPassword &&
                                      !string.IsNullOrEmpty(_steamConfig.steamCmdPath) &&
                                      File.Exists(_steamConfig.steamCmdPath);

                    using (new EditorGUI.DisabledScope(!canCheckAuth))
                    {
                        if (GUILayout.Button("Check Auth", GUILayout.Width(90)))
                        {
                            CheckSteamAuthAsync();
                        }
                    }
                    EditorGUILayout.EndHorizontal();

                    EditorGUILayout.Space(10);
                    EditorGUILayout.LabelField("SteamCMD", EditorStyles.boldLabel);
                    EditorGUILayout.HelpBox(
                        "Путь к steamcmd.exe — утилита Valve для загрузки билдов. " +
                        "Скачать: partner.steamgames.com/doc/sdk/uploading",
                        MessageType.None);

                    // SteamCMD Path
                    DrawSteamCmdPathField();

                    EditorGUILayout.Space(10);

                    // Depots inline editor
                    DrawDepotsEditor();

                    EditorGUILayout.Space(10);
                    EditorGUILayout.LabelField("Options", EditorStyles.boldLabel);
                    EditorGUILayout.HelpBox(
                        "Preview Mode — проверка загрузки без фактической отправки на сервер.\n" +
                        "Auto Set Live — автоматически опубликовать билд на выбранной ветке после загрузки.",
                        MessageType.None);

                    // Preview Mode
                    _steamConfig.previewMode = EditorGUILayout.Toggle(
                        new GUIContent("Preview Mode", "Validates upload without actually uploading"), 
                        _steamConfig.previewMode);

                    // Auto Set Live
                    _steamConfig.autoSetLive = EditorGUILayout.Toggle(
                        new GUIContent("Auto Set Live", "Automatically set build live on selected branch after upload"), 
                        _steamConfig.autoSetLive);

                    if (EditorGUI.EndChangeCheck())
                    {
                        EditorUtility.SetDirty(_steamConfig);
                        var at = _steamConfig.ActiveTarget;
                        if (at?.depotConfig != null)
                            EditorUtility.SetDirty(at.depotConfig);
                        RefreshSteamCache();
                        RefreshValidationCache();
                    }
                }

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        private void DrawDepotsEditor()
        {
            var activeTarget = _steamConfig.ActiveTarget;
            if (activeTarget == null) return;

            // Header
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"Depots ({activeTarget.targetType})", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            if (!string.IsNullOrEmpty(activeTarget.appId) && GUILayout.Button("Open in Steamworks", GUILayout.Width(120)))
            {
                Application.OpenURL(STEAMWORKS_DEPOTS_URL + activeTarget.appId);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.HelpBox(
                "Depot — хранилище файлов для платформы (Windows, macOS, Linux). " +
                "Depot ID = App ID + 1, +2, +3. Путь — папка с готовым билдом.",
                MessageType.None);

            // Depot Config asset (hidden, auto-created)
            if (activeTarget.depotConfig == null)
            {
                EditorGUILayout.HelpBox("Нет конфигурации депо. Нажмите 'Add Depot' чтобы создать.", MessageType.Info);

                if (GUILayout.Button("+ Add Depot"))
                {
                    CreateDepotConfigIfNeeded();
                    AddNewDepot();
                }
                return;
            }

            // Depots list
            var depots = activeTarget.depotConfig.depots;
            int removeIndex = -1;

            for (int i = 0; i < depots.Count; i++)
            {
                var depot = depots[i];

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Header row
                EditorGUILayout.BeginHorizontal();

                depot.enabled = EditorGUILayout.Toggle(depot.enabled, GUILayout.Width(20));

                GUI.enabled = depot.enabled;

                // Status icon
                var fullBuildPath = GetFullBuildPath(depot);
                var pathExists = !string.IsNullOrEmpty(depot.buildPath) && Directory.Exists(fullBuildPath);
                var statusIcon = pathExists ? "✓" : "⚠";
                var statusTooltip = pathExists ? "Build folder exists" : "Build folder not found";

                EditorGUILayout.LabelField(new GUIContent($"{statusIcon} {depot.displayName}", statusTooltip), 
                    EditorStyles.boldLabel, GUILayout.Width(150));

                // Quick actions next to each depot
                if (!string.IsNullOrEmpty(depot.buildPath))
                {
                    if (!pathExists)
                    {
                        if (GUILayout.Button("Create", GUILayout.Width(55), GUILayout.Height(18)))
                        {
                            TryCreateAndRevealFolder(fullBuildPath);
                        }
                    }
                    else
                    {
                        if (GUILayout.Button("Open", GUILayout.Width(45), GUILayout.Height(18)))
                        {
                            TryRevealFolder(fullBuildPath);
                        }

                        using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(_steamConfig?.ActiveTarget?.appId)))
                        {
                            var appIdFilePath = Path.Combine(fullBuildPath, "steam_appid.txt");
                            var hasAppIdFile = File.Exists(appIdFilePath);

                            if (!hasAppIdFile)
                            {
                                if (GUILayout.Button("AppID+", GUILayout.Width(55), GUILayout.Height(18)))
                                {
                                    TryCreateSteamAppIdFile(depot, appIdFilePath);
                                }
                            }
                            else
                            {
                                if (GUILayout.Button("AppID", GUILayout.Width(50), GUILayout.Height(18)))
                                {
                                    TryRevealFile(appIdFilePath);
                                }
                            }
                        }
                    }
                }

                GUILayout.FlexibleSpace();

                EditorGUILayout.LabelField(depot.depotId, EditorStyles.miniLabel, GUILayout.Width(80));

                GUI.enabled = true;
                if (GUILayout.Button("✕", GUILayout.Width(22), GUILayout.Height(18)))
                {
                    if (EditorUtility.DisplayDialog("Remove Depot", 
                        $"Remove depot '{depot.displayName}'?", "Remove", "Cancel"))
                    {
                        removeIndex = i;
                    }
                }
                EditorGUILayout.EndHorizontal();

                GUI.enabled = depot.enabled;

                // Row 1: Name + Depot ID
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(new GUIContent("Name", "Display name for this depot"), GUILayout.Width(50));
                depot.displayName = EditorGUILayout.TextField(depot.displayName, GUILayout.Width(120));

                EditorGUILayout.LabelField(new GUIContent("Depot ID", 
                    "Find at Steamworks → App → Depots.\nUsually App ID + 1, +2, etc."), GUILayout.Width(55));
                depot.depotId = EditorGUILayout.TextField(depot.depotId, GUILayout.Width(100));
                EditorGUILayout.EndHorizontal();

                // Row 2: Platform
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Platform", GUILayout.Width(50));
                depot.buildTarget = (BuildTarget)EditorGUILayout.EnumPopup(depot.buildTarget);
                EditorGUILayout.EndHorizontal();

                // Row 3: Build Path
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(new GUIContent("Build Path", "Relative path to build output folder"), 
                    GUILayout.Width(65));
                depot.buildPath = EditorGUILayout.TextField(depot.buildPath);

                if (GUILayout.Button("...", GUILayout.Width(25)))
                {
                    var startPath = string.IsNullOrEmpty(depot.buildPath) ? "Builds" : depot.buildPath;
                    var path = EditorUtility.OpenFolderPanel("Select Build Folder", startPath, "");
                    if (!string.IsNullOrEmpty(path))
                    {
                        var projectPath = Path.GetDirectoryName(Application.dataPath);
                        if (path.StartsWith(projectPath))
                        {
                            path = path.Substring(projectPath.Length + 1);
                        }
                        depot.buildPath = path;
                    }
                }

                if (GUILayout.Button("Open", GUILayout.Width(45)))
                {
                    var fullPath = Path.Combine(Path.GetDirectoryName(Application.dataPath), depot.buildPath);
                    if (Directory.Exists(fullPath))
                    {
                        EditorUtility.RevealInFinder(fullPath);
                    }
                    else
                    {
                        if (EditorUtility.DisplayDialog("Folder Not Found", 
                            $"Create folder '{depot.buildPath}'?", "Create", "Cancel"))
                        {
                            Directory.CreateDirectory(fullPath);
                            EditorUtility.RevealInFinder(fullPath);
                        }
                    }
                }
                EditorGUILayout.EndHorizontal();

                // Row 4: File filters (expandable)
                var hasFilters = !string.IsNullOrEmpty(depot.includePatterns) || 
                                !string.IsNullOrEmpty(depot.excludePatterns);
                var filterKey = $"BuildPublisher_DepotFilter_{i}";
                var showFilters = EditorPrefs.GetBool(filterKey, hasFilters);

                var newShowFilters = EditorGUILayout.Foldout(showFilters, "File Filters", true);
                if (newShowFilters != showFilters)
                {
                    EditorPrefs.SetBool(filterKey, newShowFilters);
                }

                if (newShowFilters)
                {
                    EditorGUI.indentLevel++;

                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(new GUIContent("Include", 
                        "Comma-separated patterns to include.\nEmpty = include all files.\nExample: *.exe, *.dll"), 
                        GUILayout.Width(50));
                    depot.includePatterns = EditorGUILayout.TextField(depot.includePatterns);
                    EditorGUILayout.EndHorizontal();

                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(new GUIContent("Exclude", 
                        "Comma-separated patterns to exclude.\nExample: *.pdb, *.log, *.meta"), 
                        GUILayout.Width(50));
                    depot.excludePatterns = EditorGUILayout.TextField(depot.excludePatterns);
                    EditorGUILayout.EndHorizontal();

                    EditorGUI.indentLevel--;
                }

                GUI.enabled = true;

                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(2);
            }

            // Remove depot if requested
            if (removeIndex >= 0)
            {
                depots.RemoveAt(removeIndex);
                EditorUtility.SetDirty(activeTarget.depotConfig);
                RefreshSteamCache();
            }

            // Add depot button
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("+ Add Depot", GUILayout.Width(100)))
            {
                AddNewDepot();
            }
            EditorGUILayout.EndHorizontal();
        }

        private void CreateDepotConfigIfNeeded()
        {
            var activeTarget = _steamConfig.ActiveTarget;
            if (activeTarget == null) return;
            if (activeTarget.depotConfig != null) return;

            // Auto-create depot config next to steam config
            var steamConfigPath = AssetDatabase.GetAssetPath(_steamConfig);
            var directory = Path.GetDirectoryName(steamConfigPath);
            var suffix = activeTarget.targetType == SteamBuildTargetType.Main ? "" : $"_{activeTarget.targetType}";
            var depotConfigPath = Path.Combine(directory, $"DepotConfig{suffix}.asset");

            // Ensure unique name
            depotConfigPath = AssetDatabase.GenerateUniqueAssetPath(depotConfigPath);

            var config = ScriptableObject.CreateInstance<DepotConfig>();
            AssetDatabase.CreateAsset(config, depotConfigPath);

            activeTarget.depotConfig = config;
            EditorUtility.SetDirty(_steamConfig);
            AssetDatabase.SaveAssets();
        }

        private void AddNewDepot()
        {
            CreateDepotConfigIfNeeded();

            var activeTarget = _steamConfig.ActiveTarget;
            if (activeTarget?.depotConfig == null) return;

            var depots = activeTarget.depotConfig.depots;

            // Calculate default depot ID
            var defaultDepotId = "";
            if (!string.IsNullOrEmpty(activeTarget.appId) && long.TryParse(activeTarget.appId, out var appId))
            {
                defaultDepotId = (appId + depots.Count + 1).ToString();
            }

            // Determine platform based on existing depots
            var platform = BuildTarget.StandaloneWindows64;
            var platformName = "Windows x64";

            if (depots.Any(d => d.buildTarget == BuildTarget.StandaloneWindows64))
            {
                if (!depots.Any(d => d.buildTarget == BuildTarget.StandaloneLinux64))
                {
                    platform = BuildTarget.StandaloneLinux64;
                    platformName = "Linux x64";
                }
                else if (!depots.Any(d => d.buildTarget == BuildTarget.StandaloneOSX))
                {
                    platform = BuildTarget.StandaloneOSX;
                    platformName = "macOS";
                }
            }

            depots.Add(new DepotEntry
            {
                depotId = defaultDepotId,
                displayName = platformName,
                buildTarget = platform,
                buildPath = $"Builds/{platformName.Replace(" ", "")}",
                enabled = true
            });

            EditorUtility.SetDirty(activeTarget.depotConfig);
            RefreshSteamCache();
        }

        private void DrawSteamCmdPathField()
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(new GUIContent("SteamCMD Path *", 
                "Path to steamcmd.exe\nDownload from: partner.steamgames.com/doc/sdk"), 
                GUILayout.Width(120));
            
            if (_steamConfig != null)
            {
                _steamConfig.steamCmdPath = EditorGUILayout.TextField(_steamConfig.steamCmdPath);
            }
            
            if (GUILayout.Button("...", GUILayout.Width(25)))
            {
                var path = EditorUtility.OpenFilePanel("Select SteamCMD", "", 
                    Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "sh");
                if (!string.IsNullOrEmpty(path) && _steamConfig != null)
                {
                    _steamConfig.steamCmdPath = path;
                    EditorUtility.SetDirty(_steamConfig);
                }
            }
            EditorGUILayout.EndHorizontal();

            // Search button
            if (_steamConfig != null && (string.IsNullOrEmpty(_steamConfig.steamCmdPath) || 
                !File.Exists(_steamConfig.steamCmdPath)))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space(124);
                
                GUI.enabled = !_isSearchingSteamCmd;
                if (GUILayout.Button(_isSearchingSteamCmd ? _searchProgress : "🔍 Search on all drives"))
                {
                    SearchSteamCmdAsync();
                }
                GUI.enabled = true;
                
                if (GUILayout.Button("Download", GUILayout.Width(70)))
                {
                    Application.OpenURL("https://developer.valvesoftware.com/wiki/SteamCMD#Downloading_SteamCMD");
                }
                EditorGUILayout.EndHorizontal();

                // Show search results
                if (_steamCmdResults != null && _steamCmdResults.Count > 0)
                {
                    EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                    EditorGUILayout.LabelField("Found:", EditorStyles.boldLabel);
                    
                    foreach (var result in _steamCmdResults.Take(5))
                    {
                        EditorGUILayout.BeginHorizontal();
                        EditorGUILayout.LabelField(result.Path, EditorStyles.miniLabel);
                        if (GUILayout.Button("Use", GUILayout.Width(40)))
                        {
                            _steamConfig.steamCmdPath = result.Path;
                            EditorUtility.SetDirty(_steamConfig);
                            _steamCmdResults = null;
                        }
                        EditorGUILayout.EndHorizontal();
                    }
                    
                    if (_steamCmdResults.Count > 5)
                    {
                        EditorGUILayout.LabelField($"... and {_steamCmdResults.Count - 5} more", EditorStyles.miniLabel);
                    }
                    
                    EditorGUILayout.EndVertical();
                }
            }
            else if (_steamConfig != null && File.Exists(_steamConfig.steamCmdPath))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Space(124);
                GUI.contentColor = Color.green;
                EditorGUILayout.LabelField("✓ Found", EditorStyles.miniLabel);
                GUI.contentColor = Color.white;
                EditorGUILayout.EndHorizontal();
            }
        }

        private void DrawBuildSettingsPanel()
        {
            _foldoutBuild = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutBuild, "Build Settings");

            if (_foldoutBuild)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Тип сборки берётся из активного Steam-таргета (Main/PT/Demo) — тумблер выше.
                // Показываем, какой scripting-define уедет в билд и как его прочтёт рантайм.
                var flavorDefines = GetActiveFlavorDefines();
                var flavorName = _steamConfig != null ? _steamConfig.activeBuildTarget.ToString() : "Main";
                var flavorDefineText = flavorDefines.Length > 0 ? string.Join(", ", flavorDefines) : "— (Normal, без define)";
                EditorGUILayout.LabelField("Build flavor:", $"{flavorName}   →   {flavorDefineText}");

                EditorGUILayout.HelpBox(
                    "Описание билда — отображается в Steamworks на странице Builds.",
                    MessageType.None);

                _autoVersionInDescription = EditorGUILayout.Toggle(
                    new GUIContent("Auto Version", "Автоматически подставлять текущую версию в описание"),
                    _autoVersionInDescription);

                if (_autoVersionInDescription)
                {
                    var version = _patchNotesData != null ? _patchNotesData.currentVersion : PlayerSettings.bundleVersion;
                    if (!string.IsNullOrEmpty(version))
                        _buildDescription = $"v{version}";
                    GUI.enabled = false;
                }

                _buildDescription = EditorGUILayout.TextField(
                    new GUIContent("Description", "Текст описания, который увидите в Steamworks → Builds"),
                    _buildDescription);

                GUI.enabled = true;

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        private void DrawCheatsSection()
        {
            // Lazy-load from EditorPrefs
            if (!_cheatsLoaded)
            {
                _cheatPassword = CheatPasswordSettings.CheatPassword;
                _cheatsEnabled = CheatPasswordSettings.CheatsEnabled;
                _cheatsLoaded = true;
            }

            _foldoutCheats = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutCheats, "Cheat Codes");

            if (_foldoutCheats)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Toggle
                EditorGUI.BeginChangeCheck();
                _cheatsEnabled = EditorGUILayout.Toggle(
                    new GUIContent("Enable Cheats in Build", "Include cheat code hash in the build"),
                    _cheatsEnabled);
                if (EditorGUI.EndChangeCheck())
                {
                    CheatPasswordSettings.CheatsEnabled = _cheatsEnabled;
                    if (!_cheatsEnabled)
                        OnCheatPasswordChanged(); // cleanup generated files
                }

                // Password + Apply button
                GUI.enabled = _cheatsEnabled;

                EditorGUILayout.BeginHorizontal();
                GUI.SetNextControlName("CheatPasswordField");
                _cheatPassword = EditorGUILayout.TextField(
                    new GUIContent("Cheat Password", "Password to unlock cheats in builds"),
                    _cheatPassword);

                var canApply = _cheatsEnabled && !string.IsNullOrEmpty(_cheatPassword);
                GUI.enabled = canApply;

                // Apply on button click or Enter key
                var applyClicked = GUILayout.Button("Apply", GUILayout.Width(60), GUILayout.Height(18));
                var enterPressed = Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return
                    && GUI.GetNameOfFocusedControl() == "CheatPasswordField";

                if (applyClicked || enterPressed)
                {
                    CheatPasswordSettings.CheatPassword = _cheatPassword;
                    OnCheatPasswordChanged();
                    if (enterPressed) Event.current.Use();
                }

                GUI.enabled = true;
                EditorGUILayout.EndHorizontal();

                // Info
                if (_cheatsEnabled && !string.IsNullOrEmpty(_cheatPassword))
                {
                    var hash = ComputeSHA256(_cheatPassword);
                    EditorGUILayout.HelpBox(
                        $"SHA256 hash baked into build:\n{hash.Substring(0, 16)}...",
                        MessageType.Info);
                }
                else if (_cheatsEnabled && string.IsNullOrEmpty(_cheatPassword))
                {
                    EditorGUILayout.HelpBox("Enter a password and click Apply.", MessageType.Warning);
                }

                // Open settings.ini button
                var iniPath = GetSettingsIniPath();
                EditorGUILayout.BeginHorizontal();
                GUI.enabled = File.Exists(iniPath);
                if (GUILayout.Button("Open settings.ini", GUILayout.Height(22)))
                {
                    EditorUtility.RevealInFinder(iniPath);
                }
                GUI.enabled = true;
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        private void OnCheatPasswordChanged()
        {
            var projectConfig = ProjectConfig.Load();
            var ns = projectConfig != null ? projectConfig.projectNamespace : "MyGame";
            var cheatsFolder = Path.Combine(Application.dataPath, ns, "Cheats");

            if (_cheatsEnabled && !string.IsNullOrEmpty(_cheatPassword))
            {
                // Generate files
                if (!Directory.Exists(cheatsFolder))
                    Directory.CreateDirectory(cheatsFolder);

                // .asmref
                var asmrefPath = Path.Combine(cheatsFolder, "ProtoSystem.Runtime.asmref");
                if (!File.Exists(asmrefPath))
                {
                    File.WriteAllText(asmrefPath,
                        "{\n    \"reference\": \"ProtoSystem.Runtime\"\n}\n",
                        new UTF8Encoding(false));
                }

                // CheatCodeHash.g.cs
                var hash = ComputeSHA256(_cheatPassword);
                var csPath = Path.Combine(cheatsFolder, "CheatCodeHash.g.cs");
                var csContent =
                    "// Auto-generated by Build Publisher. Do not edit manually.\n" +
                    "using ProtoSystem.Settings;\n" +
                    "using UnityEngine;\n\n" +
                    "namespace ProtoSystem.Cheats\n{\n" +
                    "    static class CheatCodeHashInit\n    {\n" +
                    "        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]\n" +
                    "        static void Register()\n        {\n" +
                    $"            CheatCodeHash.Hash = \"{hash}\";\n" +
                    "        }\n    }\n}\n";
                File.WriteAllText(csPath, csContent, new UTF8Encoding(false));

                // Update settings.ini if exists
                UpdateSettingsIniCheatPassword(_cheatPassword);

                AssetDatabase.Refresh();
                Debug.Log($"[BuildPublisher] Cheat hash generated in Assets/{ns}/Cheats/");
            }
            else
            {
                // Remove generated files
                if (Directory.Exists(cheatsFolder))
                {
                    try
                    {
                        // Delete files and their .meta
                        foreach (var file in Directory.GetFiles(cheatsFolder))
                            File.Delete(file);
                        Directory.Delete(cheatsFolder);

                        var metaPath = cheatsFolder + ".meta";
                        if (File.Exists(metaPath))
                            File.Delete(metaPath);

                        AssetDatabase.Refresh();
                        Debug.Log("[BuildPublisher] Cheat files removed");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[BuildPublisher] Failed to clean up cheats folder: {ex.Message}");
                    }
                }
            }
        }

        private string GetSettingsIniPath()
        {
            var settingsConfig = FindAssetOfType<ProtoSystem.Settings.SettingsConfig>();
            var fileName = settingsConfig != null ? settingsConfig.fileName : "settings.ini";
            return Path.Combine(Application.persistentDataPath, fileName);
        }

        private void UpdateSettingsIniCheatPassword(string password)
        {
            var iniPath = GetSettingsIniPath();
            if (!File.Exists(iniPath))
                return;

            var lines = new List<string>(File.ReadAllLines(iniPath));
            int cheatsStart = -1;
            int cheatcodesLine = -1;
            int nextSectionStart = -1;

            for (int i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed == "[Cheats]")
                {
                    cheatsStart = i;
                }
                else if (cheatsStart >= 0 && cheatcodesLine < 0)
                {
                    if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                    {
                        nextSectionStart = i;
                        break;
                    }
                    if (trimmed.StartsWith("cheatcodes=", StringComparison.OrdinalIgnoreCase))
                    {
                        cheatcodesLine = i;
                    }
                }
            }

            if (cheatsStart >= 0 && cheatcodesLine >= 0)
            {
                // Update existing
                lines[cheatcodesLine] = $"cheatcodes={password}";
            }
            else if (cheatsStart >= 0)
            {
                // Section exists but no cheatcodes key
                var insertAt = nextSectionStart >= 0 ? nextSectionStart : cheatsStart + 1;
                lines.Insert(insertAt, $"cheatcodes={password}");
            }
            else
            {
                // Add new section at end
                lines.Add("");
                lines.Add("[Cheats]");
                lines.Add($"cheatcodes={password}");
            }

            File.WriteAllLines(iniPath, lines, new UTF8Encoding(false));
            Debug.Log("[BuildPublisher] Updated [Cheats] section in settings.ini");
        }

        private static string ComputeSHA256(string input)
        {
            using (var sha256 = System.Security.Cryptography.SHA256.Create())
            {
                var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(64);
                foreach (var b in bytes)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private void DrawNotImplementedTab()
        {
            EditorGUILayout.HelpBox(
                $"{_currentTab} integration is not yet implemented.\n\n" +
                "Planned features:\n" +
                "• Configuration management\n" +
                "• Build upload\n" +
                "• Patch notes publishing",
                MessageType.Info);
        }

        #endregion

        #region Patch Notes Section

        private void DrawPatchNotesSection()
        {
            _foldoutPatchNotes = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutPatchNotes, "Version & Patch Notes");
            
            if (_foldoutPatchNotes)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                // Data asset
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Data:", GUILayout.Width(40));
                var newData = (PatchNotesData)EditorGUILayout.ObjectField(_patchNotesData, typeof(PatchNotesData), false);
                if (newData != _patchNotesData)
                {
                    _patchNotesData = newData;
                    LoadCurrentEntry();
                    RefreshPatchNotesCache();
                }
                
                if (GUILayout.Button("New", GUILayout.Width(45)))
                {
                    CreateNewPatchNotesData();
                }
                EditorGUILayout.EndHorizontal();

                if (_patchNotesData == null)
                {
                    EditorGUILayout.HelpBox("Create or assign PatchNotesData asset", MessageType.Warning);
                    EditorGUILayout.EndVertical();
                    EditorGUILayout.EndFoldoutHeaderGroup();
                    return;
                }

                EditorGUILayout.Space(5);

                // Version controls
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Version:", GUILayout.Width(55));
                
                EditorGUI.BeginChangeCheck();
                var newVersion = EditorGUILayout.TextField(_patchNotesData.currentVersion, GUILayout.Width(80));
                if (EditorGUI.EndChangeCheck() && newVersion != _patchNotesData.currentVersion)
                {
                    _patchNotesData.currentVersion = newVersion;
                    SyncPlayerSettingsVersion();
                    EditorUtility.SetDirty(_patchNotesData);
                }

                if (GUILayout.Button("+0.0.1", GUILayout.Width(50))) IncrementVersion(VersionIncrement.Patch);
                if (GUILayout.Button("+0.1.0", GUILayout.Width(50))) IncrementVersion(VersionIncrement.Minor);
                if (GUILayout.Button("+1.0.0", GUILayout.Width(50))) IncrementVersion(VersionIncrement.Major);
                
                EditorGUILayout.EndHorizontal();

                // Entry info
                if (_currentEntry != null)
                {
                    var authorsStr = _currentEntry.authors?.Count > 0 
                        ? string.Join(", ", _currentEntry.authors.Take(3)) 
                        : "None";
                    if (_currentEntry.authors?.Count > 3) authorsStr += "...";
                    
                    EditorGUILayout.LabelField($"Commits: {_currentEntry.commitHashes?.Count ?? 0} | Authors: {authorsStr}", 
                        EditorStyles.miniLabel);
                }

                EditorGUILayout.Space(5);

                // Template
                if (_cache.templateNames.Length > 0)
                {
                    _selectedTemplateIndex = Mathf.Clamp(_selectedTemplateIndex, 0, _cache.templateNames.Length - 1);
                    _selectedTemplateIndex = EditorGUILayout.Popup("Template:", _selectedTemplateIndex, _cache.templateNames);
                }

                // Content
                EditorGUILayout.LabelField("Patch Notes (Markdown):");
                
                if (_currentEntry != null)
                {
                    EditorGUI.BeginChangeCheck();
                    _currentEntry.content = WrappedScrollArea(_currentEntry.content, ref _notesScrollPos, ref _notesWidth, 100, 320);
                    if (EditorGUI.EndChangeCheck())
                    {
                        EditorUtility.SetDirty(_patchNotesData);
                    }
                }

                // Actions
                EditorGUILayout.BeginHorizontal();
                
                GUI.enabled = _cache.commitCount > 0;
                if (GUILayout.Button($"From Git ({_cache.commitCount} commits)"))
                {
                    GenerateFromGitCommits();
                }
                GUI.enabled = true;
                
                _showBBCodePreview = GUILayout.Toggle(_showBBCodePreview, "BBCode", "Button", GUILayout.Width(60));
                
                if (GUILayout.Button("Save", GUILayout.Width(50)))
                {
                    SavePatchNotes();
                }
                
                EditorGUILayout.EndHorizontal();

                // BBCode preview
                if (_showBBCodePreview && _currentEntry != null && !string.IsNullOrEmpty(_currentEntry.content))
                {
                    EditorGUILayout.Space(5);
                    EditorGUILayout.LabelField("BBCode Preview:", EditorStyles.boldLabel);
                    
                    var bbcode = MarkdownToBBCode.Convert(_currentEntry.content);
                    WrappedScrollArea(bbcode, ref _bbcodeScrollPos, ref _bbcodeWidth, 60, 240);
                }

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        private void DrawHistorySection()
        {
            if (_patchNotesData?.entries == null || _patchNotesData.entries.Count == 0)
                return;

            _foldoutHistory = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutHistory, _cache.historyInfo);
            
            if (_foldoutHistory)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                
                _historyScrollPos = EditorGUILayout.BeginScrollView(_historyScrollPos, GUILayout.MaxHeight(150));
                
                foreach (var entry in _patchNotesData.entries)
                {
                    var isCurrent = entry.version == _patchNotesData.currentVersion;
                    
                    EditorGUILayout.BeginHorizontal();
                    
                    var prefix = isCurrent ? "► " : "  ";
                    var style = isCurrent ? EditorStyles.boldLabel : EditorStyles.label;
                    
                    EditorGUILayout.LabelField($"{prefix}{entry.version}", style, GUILayout.Width(80));
                    EditorGUILayout.LabelField(entry.date ?? "", GUILayout.Width(80));
                    EditorGUILayout.LabelField($"{entry.commitHashes?.Count ?? 0}c, {entry.authors?.Count ?? 0}a", 
                        EditorStyles.miniLabel, GUILayout.Width(60));
                    
                    if (!isCurrent && GUILayout.Button("Load", GUILayout.Width(45)))
                    {
                        _patchNotesData.currentVersion = entry.version;
                        _currentEntry = entry;
                        EditorUtility.SetDirty(_patchNotesData);
                    }
                    
                    EditorGUILayout.EndHorizontal();
                }
                
                EditorGUILayout.EndScrollView();
                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        #endregion

        #region Git Section

        private void DrawGitSection()
        {
            _foldoutGit = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutGit, "Git Integration");
            
            if (_foldoutGit)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                if (!_cache.gitAvailable)
                {
                    EditorGUILayout.HelpBox("Git not found in PATH", MessageType.Warning);
                }
                else if (!_cache.isGitRepo)
                {
                    EditorGUILayout.HelpBox("Not a Git repository", MessageType.Info);
                }
                else
                {
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField($"Branch: {_cache.currentBranch}", GUILayout.Width(200));
                    EditorGUILayout.LabelField($"Last Tag: {_cache.lastTag ?? "None"}");
                    EditorGUILayout.EndHorizontal();

                    EditorGUILayout.LabelField($"New commits: {_cache.commitCount}");

                    EditorGUILayout.Space(5);

                    _createGitTag = EditorGUILayout.Toggle("Create tag on publish", _createGitTag);
                    
                    GUI.enabled = _createGitTag;
                    _pushGitTag = EditorGUILayout.Toggle("Push tag to remote", _pushGitTag);
                    GUI.enabled = true;

                    if (_cache.commitCount > 0 && GUILayout.Button($"View {_cache.commitCount} commits"))
                    {
                        ShowCommitsPopup();
                    }
                }

                EditorGUILayout.EndVertical();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        #endregion

        #region Action Buttons

        private void DrawActionButtons()
        {
            // Show validation status
            var buildIssues = ValidateBuildSetup();
            var uploadIssues = ValidateUploadSetup();

            if (buildIssues.Count > 0 || uploadIssues.Count > 0)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                GUI.contentColor = new Color(1f, 0.7f, 0.3f);
                EditorGUILayout.LabelField("⚠ Setup Issues:", EditorStyles.boldLabel);
                GUI.contentColor = Color.white;

                // Show first 3 issues
                var allIssues = buildIssues.Union(uploadIssues).Distinct().Take(3);
                foreach (var issue in allIssues)
                {
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField($"  • {issue}", EditorStyles.miniLabel);

                    if (TryExtractBuildFolderIssuePath(issue, out var buildFolderPath, out var isEmptyFolder))
                    {
                        var folderExists = !string.IsNullOrEmpty(buildFolderPath) && Directory.Exists(buildFolderPath);

                        if (!folderExists && !isEmptyFolder)
                        {
                            if (GUILayout.Button("Create Folder", GUILayout.Width(95)))
                            {
                                TryCreateAndRevealFolder(buildFolderPath);
                            }
                        }

                        if (folderExists || isEmptyFolder)
                        {
                            if (GUILayout.Button("Open", GUILayout.Width(45)))
                            {
                                TryRevealFolder(buildFolderPath);
                            }
                        }
                    }

                    EditorGUILayout.EndHorizontal();
                }

                var remaining = buildIssues.Union(uploadIssues).Distinct().Count() - 3;
                if (remaining > 0)
                {
                    EditorGUILayout.LabelField($"  ... and {remaining} more", EditorStyles.miniLabel);
                }

                EditorGUILayout.EndVertical();
            }

            // Target indicator above buttons
            var activeTarget = _steamConfig?.ActiveTarget;
            if (activeTarget != null)
            {
                var targetLabel = $"Upload to: {activeTarget.targetType}";
                if (!string.IsNullOrEmpty(activeTarget.appId))
                    targetLabel += $" (App {activeTarget.appId})";
                if (!string.IsNullOrEmpty(activeTarget.appName))
                    targetLabel += $" — {activeTarget.appName}";
                EditorGUILayout.LabelField(targetLabel, EditorStyles.boldLabel);
            }

            // Buttons
            EditorGUILayout.BeginHorizontal();

            // Build Only - needs depot config
            var canBuild = !_isProcessing && buildIssues.Count == 0;
            GUI.enabled = canBuild;
            if (GUILayout.Button(new GUIContent("Build Only", 
                canBuild ? "Build the game for selected depot" : string.Join("\n", buildIssues.Take(3))), 
                GUILayout.Height(30)))
            {
                BuildOnly();
            }

            // Upload Only - needs build + steam setup
            var canUpload = !_isProcessing && uploadIssues.Count == 0;
            GUI.enabled = canUpload;
            if (GUILayout.Button(new GUIContent("Upload Only", 
                canUpload ? "Upload existing build to Steam" : string.Join("\n", uploadIssues.Take(3))), 
                GUILayout.Height(30)))
            {
                UploadOnly();
            }

            // Build & Publish - needs steam setup (will build)
            var publishIssues = uploadIssues
                .Where(i => !i.Contains("Build folder"))
                .ToList();
            var canPublish = !_isProcessing && publishIssues.Count == 0;

            GUI.enabled = canPublish;
            GUI.backgroundColor = canPublish ? new Color(0.4f, 0.8f, 0.4f) : Color.gray;
            if (GUILayout.Button(new GUIContent("Build & Publish", 
                canPublish ? "Build and upload to Steam" : string.Join("\n", publishIssues.Take(3))), 
                GUILayout.Height(30)))
            {
                BuildAndPublish();
            }
            GUI.backgroundColor = Color.white;

            EditorGUILayout.EndHorizontal();

            // Предыдущая кнопка могла оставить GUI выключенным, а DisabledScope
            // только сужает доступность — своё состояние считаем с чистого листа
            GUI.enabled = true;

            // Вся пачка приложений разом: Main → Playtest → Demo.
            // Отдельной строкой и другим цветом — операция долгая и не отменяемая
            // на полпути, случайно попасть по ней вместо соседней кнопки не должно
            var allTargets = _steamConfig != null
                ? _steamConfig.GetEnabledTargets().Where(t => t.Validate(out _))
                    .OrderBy(t => TargetOrder(t.targetType)).ToList()
                : new List<SteamAppTarget>();
            var canBuildAll = !_isProcessing && allTargets.Count > 0 && _cache.steamConfigValid;

            using (new EditorGUI.DisabledScope(!canBuildAll))
            {
                GUI.backgroundColor = canBuildAll ? new Color(0.45f, 0.65f, 0.95f) : Color.gray;
                var allNames = string.Join(" → ", allTargets.Select(t => t.ShortName));
                var allTip = canBuildAll
                    ? $"Собрать и залить подряд: {allNames}.\nСбой сборки прерывает очередь, заливка повторяется до 5 раз."
                    : (allTargets.Count == 0 ? "Нет настроенных приложений" : _cache.steamConfigError);

                if (GUILayout.Button(new GUIContent(
                        $"Build & Upload All builds ({allTargets.Count})", allTip),
                        GUILayout.Height(26)))
                {
                    BuildAndPublishAll();
                }
                GUI.backgroundColor = Color.white;
            }

            GUI.enabled = true;
        }

        private static bool TryExtractBuildFolderIssuePath(string issue, out string path, out bool isEmptyFolder)
        {
            path = null;
            isEmptyFolder = false;

            if (string.IsNullOrEmpty(issue)) return false;

            const string notFoundPrefix = "Build folder not found:";
            const string emptyPrefix = "Build folder is empty:";

            if (issue.StartsWith(notFoundPrefix, StringComparison.Ordinal))
            {
                path = issue.Substring(notFoundPrefix.Length).Trim();
                isEmptyFolder = false;
                return !string.IsNullOrEmpty(path);
            }

            if (issue.StartsWith(emptyPrefix, StringComparison.Ordinal))
            {
                path = issue.Substring(emptyPrefix.Length).Trim();
                isEmptyFolder = true;
                return !string.IsNullOrEmpty(path);
            }

            return false;
        }

        private void TryCreateAndRevealFolder(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;

            try
            {
                Directory.CreateDirectory(folderPath);
                TryRevealFolder(folderPath);

                // Invalidate cached validation results
                _cache.buildIssues = null;
                _cache.uploadIssues = null;
                Repaint();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BuildPublisher] Failed to create folder '{folderPath}': {ex}");
                EditorUtility.DisplayDialog("Create Folder Failed", ex.Message, "OK");
            }
        }

        private void TryRevealFolder(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;

            try
            {
                if (Directory.Exists(folderPath))
                {
                    EditorUtility.RevealInFinder(folderPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BuildPublisher] Failed to open folder '{folderPath}': {ex}");
            }
        }

        private void TryRevealFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;

            try
            {
                if (File.Exists(filePath))
                {
                    EditorUtility.RevealInFinder(filePath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BuildPublisher] Failed to reveal file '{filePath}': {ex}");
            }
        }

        private void TryCreateSteamAppIdFile(DepotEntry depot, string appIdFilePath)
        {
            try
            {
                var activeTarget = _steamConfig?.ActiveTarget;
                if (activeTarget == null || string.IsNullOrEmpty(activeTarget.appId))
                {
                    EditorUtility.DisplayDialog("Create steam_appid.txt", "Steam App ID is not set in config.", "OK");
                    return;
                }

                var folder = Path.GetDirectoryName(appIdFilePath);
                if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                }

                File.WriteAllText(appIdFilePath, activeTarget.appId.Trim() + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                // Ensure it won't be uploaded by SteamCMD
                EnsureExcludePattern(depot, "steam_appid.txt");

                if (activeTarget.depotConfig != null)
                {
                    EditorUtility.SetDirty(activeTarget.depotConfig);
                }

                TryRevealFile(appIdFilePath);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BuildPublisher] Failed to create steam_appid.txt: {ex}");
                EditorUtility.DisplayDialog("Create steam_appid.txt Failed", ex.Message, "OK");
            }
        }

        private static void EnsureExcludePattern(DepotEntry depot, string pattern)
        {
            if (depot == null || string.IsNullOrWhiteSpace(pattern)) return;

            var existing = string.IsNullOrWhiteSpace(depot.excludePatterns)
                ? Array.Empty<string>()
                : depot.excludePatterns.Split(',');

            foreach (var p in existing)
            {
                if (string.Equals(p?.Trim(), pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            depot.excludePatterns = string.IsNullOrWhiteSpace(depot.excludePatterns)
                ? pattern
                : depot.excludePatterns.TrimEnd() + ", " + pattern;
        }

        private void DrawStatusBar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            
            GUI.contentColor = _statusColor;
            EditorGUILayout.LabelField($"● {_statusMessage}");
            GUI.contentColor = Color.white;
            
            EditorGUILayout.EndHorizontal();

            if (_liveLog.Count > 0)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                var style = new GUIStyle(EditorStyles.miniLabel) { wordWrap = false, richText = false };
                style.normal.textColor = new Color(0.7f, 0.7f, 0.7f);
                foreach (var line in _liveLog)
                    EditorGUILayout.LabelField(line, style, GUILayout.Height(14));
                EditorGUILayout.EndVertical();
            }
        }

        /// <summary>Добавить строку живого лога (null/пусто — игнор); хранятся последние LiveLogMaxLines.</summary>
        private void AppendLiveLog(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            _liveLog.Add(line.Trim());
            while (_liveLog.Count > LiveLogMaxLines)
                _liveLog.RemoveAt(0);
        }

        #endregion

        #region Actions

        private async void SearchSteamCmdAsync()
        {
            _isSearchingSteamCmd = true;
            _steamCmdResults = new List<SDKSearchResult>();
            _searchProgress = "Searching...";
            Repaint();

            await Task.Run(() =>
            {
                var drives = DriveInfo.GetDrives()
                    .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                    .ToArray();

                foreach (var drive in drives)
                {
                    _searchProgress = $"Searching {drive.Name}...";
                    
                    try
                    {
                        SearchInDirectory(drive.RootDirectory.FullName, "steamcmd.exe", 4);
                    }
                    catch { }
                }
            });

            // Add known paths
            var knownPaths = SDKPathFinder.FindSteamCmd();
            foreach (var path in knownPaths)
            {
                if (!_steamCmdResults.Any(r => r.Path == path.Path))
                {
                    _steamCmdResults.Insert(0, path);
                }
            }

            _isSearchingSteamCmd = false;
            _searchProgress = "";
            Repaint();
        }

        private void SearchInDirectory(string path, string fileName, int maxDepth)
        {
            if (maxDepth <= 0) return;

            try
            {
                var files = Directory.GetFiles(path, fileName, SearchOption.TopDirectoryOnly);
                foreach (var file in files)
                {
                    _steamCmdResults.Add(new SDKSearchResult { Path = file, IsValid = true, Source = "Disk" });
                }

                foreach (var dir in Directory.GetDirectories(path))
                {
                    var dirName = Path.GetFileName(dir).ToLower();
                    
                    // Skip system and hidden directories
                    if (dirName.StartsWith(".") || dirName == "windows" || dirName == "$recycle.bin" ||
                        dirName == "system volume information" || dirName == "programdata")
                        continue;

                    SearchInDirectory(dir, fileName, maxDepth - 1);
                }
            }
            catch { }
        }

        private void IncrementVersion(VersionIncrement increment)
        {
            if (_patchNotesData == null) return;

            _patchNotesData.IncrementVersion(increment);
            _currentEntry = _patchNotesData.GetOrCreateCurrent();
            SyncPlayerSettingsVersion();

            EditorUtility.SetDirty(_patchNotesData);
            AssetDatabase.SaveAssets();

            SetStatus($"Version: {_patchNotesData.currentVersion}", Color.green);
            Repaint();
        }

        private void SyncPlayerSettingsVersion()
        {
            if (_patchNotesData == null || !_patchNotesData.syncWithPlayerSettings) return;
            PlayerSettings.bundleVersion = _patchNotesData.currentVersion;
        }

        private void CreateNewSteamConfig()
        {
            var path = EditorUtility.SaveFilePanelInProject("Create Steam Config", "SteamConfig", "asset", "");

            if (!string.IsNullOrEmpty(path))
            {
                var config = SteamConfig.CreateDefault();
                AssetDatabase.CreateAsset(config, path);
                AssetDatabase.SaveAssets();
                _steamConfig = config;
                RefreshSteamCache();
                Selection.activeObject = config;
            }
        }



        private void CreateNewPatchNotesData()
        {
            var path = EditorUtility.SaveFilePanelInProject("Create Patch Notes Data", "PatchNotesData", "asset", "");

            if (!string.IsNullOrEmpty(path))
            {
                var data = PatchNotesData.CreateDefault();
                AssetDatabase.CreateAsset(data, path);
                AssetDatabase.SaveAssets();
                _patchNotesData = data;
                LoadCurrentEntry();
                RefreshPatchNotesCache();
                Selection.activeObject = data;
            }
        }

        private void ShowPasswordDialog()
        {
            if (_steamConfig == null || string.IsNullOrEmpty(_steamConfig.username))
            {
                EditorUtility.DisplayDialog("Error", "Set username first", "OK");
                return;
            }

            var password = EditorInputDialog.Show(
                "Steam Password",
                $"Enter password for {_steamConfig.username}:\n\n⚠️ Warning: Password stored insecurely!",
                "", true);

            if (!string.IsNullOrEmpty(password))
            {
                SecureCredentials.SetPassword("steam", _steamConfig.username, password);
                RefreshSteamCache();
                SetStatus("Password saved", Color.green);
            }
        }

        private void GenerateFromGitCommits()
        {
            if (_cache.recentCommits == null || _cache.recentCommits.Count == 0)
            {
                EditorUtility.DisplayDialog("No Commits", "No new commits found", "OK");
                return;
            }

            if (_currentEntry == null) LoadCurrentEntry();

            _currentEntry.commitEntries.Clear();
            _currentEntry.commitHashes.Clear();
            _currentEntry.authors.Clear();
            _currentEntry.date = DateTime.Now.ToString("yyyy-MM-dd");

            var taggedEntries = GitIntegration.ParseCommitsToEntries(_cache.recentCommits, _tagConfig);
            
            foreach (var commit in _cache.recentCommits)
            {
                _currentEntry.commitHashes.Add(commit.Hash);
                if (!string.IsNullOrEmpty(commit.Author) && !_currentEntry.authors.Contains(commit.Author))
                {
                    _currentEntry.authors.Add(commit.Author);
                }
            }
            
            if (taggedEntries.Count > 0)
            {
                _currentEntry.commitEntries = taggedEntries;
                _currentEntry.GenerateContentFromCommits(_tagConfig, true);
            }
            else
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("### Changes");
                sb.AppendLine();
                
                foreach (var commit in _cache.recentCommits.Take(50))
                {
                    sb.AppendLine($"- {commit.Subject}");
                    
                    _currentEntry.commitEntries.Add(new CommitEntry
                    {
                        message = commit.Subject,
                        commitHash = commit.Hash,
                        shortHash = commit.ShortHash,
                        author = commit.Author,
                        date = commit.Date.ToString("yyyy-MM-dd"),
                        includeInPublic = true
                    });
                }
                
                _currentEntry.content = sb.ToString();
            }
            
            _currentEntry.authors.Sort();
            EditorUtility.SetDirty(_patchNotesData);
            
            SetStatus($"Generated: {_currentEntry.commitEntries.Count} entries, {_currentEntry.authors.Count} authors", Color.green);
        }

        private void SavePatchNotes()
        {
            if (_patchNotesData == null || _currentEntry == null) return;
            
            _currentEntry.date = DateTime.Now.ToString("yyyy-MM-dd");
            
            if (!_patchNotesData.entries.Contains(_currentEntry))
            {
                _patchNotesData.entries.Insert(0, _currentEntry);
            }
            
            EditorUtility.SetDirty(_patchNotesData);
            AssetDatabase.SaveAssets();
            
            RefreshGitCache();
            RefreshPatchNotesCache();
            
            SetStatus("Patch notes saved", Color.green);
        }

        private void ShowCommitsPopup()
        {
            if (_cache.recentCommits == null) return;
            
            var sb = new System.Text.StringBuilder();
            
            foreach (var commit in _cache.recentCommits.Take(20))
            {
                sb.AppendLine($"[{commit.ShortHash}] {commit.Author}: {commit.Subject}");
            }
            
            if (_cache.recentCommits.Count > 20)
            {
                sb.AppendLine($"... and {_cache.recentCommits.Count - 20} more");
            }
            
            EditorUtility.DisplayDialog("New Commits", sb.ToString(), "OK");
        }

        private async void BuildOnly()
        {
            // Force refresh validation before action
            var issues = ValidateBuildSetupInternal();
            if (issues.Count > 0)
            {
                var message = "Cannot build:\n\n" + string.Join("\n", issues.Select(i => $"• {i}"));
                EditorUtility.DisplayDialog("Build Validation Failed", message, "OK");
                SetStatus($"Validation failed: {issues.Count} issues", Color.red);
                return;
            }

            var depot = _steamConfig.ActiveTarget.depotConfig.GetEnabledDepots()[_selectedDepotIndex];

            SetStatus($"Building {depot.displayName}...", Color.yellow);
            _isProcessing = true;
            Repaint();

            try
            {
                var buildPath = GetFullBuildPath(depot);
                var exeName = GetExecutableName(depot.buildTarget);
                var fullPath = Path.Combine(buildPath, exeName);

                // Ensure directory exists
                if (!Directory.Exists(buildPath))
                {
                    Directory.CreateDirectory(buildPath);
                }

                Debug.Log($"[BuildPublisher] Starting build: {fullPath}");
                Debug.Log($"[BuildPublisher] Target: {depot.buildTarget}");

                // Get scenes
                var scenes = EditorBuildSettings.scenes
                    .Where(s => s.enabled)
                    .Select(s => s.path)
                    .ToArray();

                if (scenes.Length == 0)
                {
                    throw new Exception("No scenes in Build Settings! Add scenes via File → Build Settings.");
                }

                Debug.Log($"[BuildPublisher] Scenes: {string.Join(", ", scenes)}");

                var buildTarget = DepotConfig.ToUnityBuildTarget(depot.buildTarget);
                var buildTargetGroup = BuildPipeline.GetBuildTargetGroup(buildTarget);

                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = fullPath,
                    target = buildTarget,
                    targetGroup = buildTargetGroup,
                    options = BuildOptions.None,
                    extraScriptingDefines = GetActiveFlavorDefines()
                };

                // Sync version before build
                if (_patchNotesData != null && _patchNotesData.syncWithPlayerSettings)
                    PlayerSettings.bundleVersion = _patchNotesData.currentVersion;

                // Run build on main thread
                await Task.Yield();

                var report = BuildPipeline.BuildPlayer(options);

                if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
                {
                    // Cleanup IL2CPP/Burst artifacts
                    var cleaned = CleanupBuildArtifacts(buildPath);
                    var cleanedMB = cleaned / (1024 * 1024f);

                    var size = report.summary.totalSize / (1024 * 1024);
                    SetStatus($"✓ Build complete: {size:F1} MB", Color.green);
                    Debug.Log($"[BuildPublisher] Build succeeded: {report.summary.totalTime}");

                    var message = $"Build finished successfully!\n\nSize: {size:F1} MB\nPath: {buildPath}";
                    if (cleaned > 0)
                        message += $"\n\nCleaned up {cleanedMB:F1} MB of build artifacts";

                    // Open folder
                    if (EditorUtility.DisplayDialog("Build Complete", message, "Open Folder", "OK"))
                    {
                        EditorUtility.RevealInFinder(buildPath);
                    }
                }
                else
                {
                    var errors = report.steps
                        .SelectMany(s => s.messages)
                        .Where(m => m.type == UnityEngine.LogType.Error)
                        .Take(5)
                        .Select(m => m.content);

                    var errorMsg = string.Join("\n", errors);
                    SetStatus($"✗ Build failed", Color.red);
                    Debug.LogError($"[BuildPublisher] Build failed:\n{errorMsg}");

                    EditorUtility.DisplayDialog("Build Failed", 
                        $"Build failed with {report.summary.totalErrors} errors.\n\nCheck Console for details.", "OK");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"✗ {ex.Message}", Color.red);
                Debug.LogError($"[BuildPublisher] Exception: {ex}");
            }

            _isProcessing = false;
            Repaint();
        }

        private List<string> ValidateBuildSetup()
        {
            // Return cached for UI, force refresh before actions
            return _cache.buildIssues ?? ValidateBuildSetupInternal();
        }

        private List<string> ValidateBuildSetupInternal()
        {
            var issues = new List<string>();

            // Steam config
            if (_steamConfig == null)
            {
                issues.Add("No Steam Config selected");
                return issues;
            }

            var activeTarget = _steamConfig.ActiveTarget;
            if (activeTarget == null)
            {
                issues.Add("No build target configured");
                return issues;
            }

            // Depot config
            if (activeTarget.depotConfig == null)
            {
                issues.Add($"No Depot Config for {activeTarget.targetType} - add at least one depot");
                return issues;
            }

            var depots = activeTarget.depotConfig.GetEnabledDepots();
            if (depots.Count == 0)
            {
                issues.Add("No enabled depots");
                return issues;
            }

            if (_selectedDepotIndex >= depots.Count)
            {
                issues.Add("Selected depot index out of range");
                return issues;
            }

            var depot = depots[_selectedDepotIndex];

            // Depot validation
            if (string.IsNullOrEmpty(depot.depotId))
            {
                issues.Add($"Depot '{depot.displayName}' has no Depot ID");
            }

            if (string.IsNullOrEmpty(depot.buildPath))
            {
                issues.Add($"Depot '{depot.displayName}' has no build path");
            }

            // Scenes
            var enabledScenes = EditorBuildSettings.scenes.Where(s => s.enabled).ToArray();
            if (enabledScenes.Length == 0)
            {
                issues.Add("No scenes in Build Settings (File → Build Settings)");
            }

            return issues;
        }

        private List<string> ValidateUploadSetup()
        {
            // Return cached for UI, force refresh before actions
            return _cache.uploadIssues ?? ValidateUploadSetupInternal();
        }

        private List<string> ValidateUploadSetupInternal()
        {
            var issues = new List<string>(ValidateBuildSetupInternal());

            if (_steamConfig == null) return issues;

            var uploadTarget = _steamConfig.ActiveTarget;

            // App ID
            if (uploadTarget == null || string.IsNullOrEmpty(uploadTarget.appId))
            {
                issues.Add("No App ID configured");
            }

            // Username
            if (string.IsNullOrEmpty(_steamConfig.username))
            {
                issues.Add("No Steam username configured");
            }

            // Password
            if (!SecureCredentials.HasPassword("steam", _steamConfig.username ?? ""))
            {
                issues.Add("Steam password not set");
            }

            // SteamCMD
            if (string.IsNullOrEmpty(_steamConfig.steamCmdPath))
            {
                issues.Add("SteamCMD path not configured");
            }
            else if (!File.Exists(_steamConfig.steamCmdPath))
            {
                issues.Add($"SteamCMD not found at: {_steamConfig.steamCmdPath}");
            }

            // Build exists
            var depots = uploadTarget?.depotConfig?.GetEnabledDepots();
            if (depots != null && depots.Count > _selectedDepotIndex)
            {
                var depot = depots[_selectedDepotIndex];
                var buildPath = GetFullBuildPath(depot);

                if (!Directory.Exists(buildPath))
                {
                    issues.Add($"Build folder not found: {buildPath}");
                }
                else
                {
                    try
                    {
                        var files = Directory.GetFiles(buildPath, "*", SearchOption.TopDirectoryOnly);
                        if (files.Length == 0)
                        {
                            issues.Add($"Build folder is empty: {buildPath}");
                        }
                    }
                    catch { }
                }
            }

            // Branches
            if (uploadTarget?.branches == null || uploadTarget.branches.Count == 0)
            {
                issues.Add("No branches configured");
            }

            return issues;
        }

        private string GetFullBuildPath(DepotEntry depot)
        {
            var projectPath = Path.GetDirectoryName(Application.dataPath);
            return Path.Combine(projectPath, depot.buildPath);
        }

        /// <summary>
        /// Scripting-define'ы типа сборки для активного Steam-таргета. Прокидываются в плеер
        /// через BuildPlayerOptions.extraScriptingDefines (не меняют постоянные Player Settings).
        /// Рантайм читает их через ProtoSystem.BuildInfo.Flavor.
        /// </summary>
        private string[] GetActiveFlavorDefines()
        {
            var type = _steamConfig != null ? _steamConfig.activeBuildTarget : SteamBuildTargetType.Main;
            switch (type)
            {
                case SteamBuildTargetType.Playtest: return new[] { "PROTO_FLAVOR_PLAYTEST" };
                case SteamBuildTargetType.Demo:     return new[] { "PROTO_FLAVOR_DEMO" };
                default:                            return System.Array.Empty<string>();
            }
        }

        /// <summary>
        /// Удалить артефакты сборки, которые не должны попадать в билд:
        /// IL2CPP backup (*_BackUpThisFolder_ButDontShipItWithYourGame),
        /// Burst debug (*_BurstDebugInformation_DoNotShip) и т.п.
        /// </summary>
        private static long CleanupBuildArtifacts(string buildPath)
        {
            if (string.IsNullOrEmpty(buildPath) || !Directory.Exists(buildPath))
                return 0;

            string[] patterns =
            {
                "*_BackUpThisFolder_ButDontShipItWithYourGame",
                "*_BurstDebugInformation_DoNotShip",
            };

            long totalSize = 0;

            foreach (var pattern in patterns)
            {
                foreach (var dir in Directory.GetDirectories(buildPath, pattern, SearchOption.AllDirectories))
                {
                    try
                    {
                        var size = GetDirectorySize(dir);
                        DeleteDirectoryWithRetry(dir);
                        totalSize += size;
                        Debug.Log($"[BuildPublisher] Cleanup: deleted '{Path.GetFileName(dir)}' ({size / (1024 * 1024f):F1} MB)");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[BuildPublisher] Cleanup: failed to delete '{dir}': {ex.Message}");
                    }
                }
            }

            if (totalSize > 0)
                Debug.Log($"[BuildPublisher] Cleanup complete: freed {totalSize / (1024 * 1024f):F1} MB");

            return totalSize;
        }

        private static void DeleteDirectoryWithRetry(string path, int maxAttempts = 3)
        {
            for (int i = 0; i < maxAttempts; i++)
            {
                try
                {
                    // Clear readonly attributes that IL2CPP/Burst may set
                    foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                    {
                        var attr = File.GetAttributes(file);
                        if ((attr & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
                    }

                    Directory.Delete(path, true);
                    return;
                }
                catch (Exception) when (i < maxAttempts - 1)
                {
                    // Wait for file handles to be released
                    System.Threading.Thread.Sleep(500);
                }
            }
        }

        private static long GetDirectorySize(string path)
        {
            long size = 0;
            foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                try { size += new FileInfo(file).Length; }
                catch { /* skip inaccessible */ }
            }
            return size;
        }

        private string GetExecutableName(BuildTarget target)
        {
            var productName = PlayerSettings.productName;
            if (string.IsNullOrEmpty(productName))
            {
                productName = Application.productName;
            }

            return target switch
            {
                BuildTarget.StandaloneWindows => $"{productName}.exe",
                BuildTarget.StandaloneWindows64 => $"{productName}.exe",
                BuildTarget.StandaloneOSX => $"{productName}.app",
                BuildTarget.StandaloneLinux64 => productName,
                _ => productName
            };
        }

        private async void UploadOnly()
        {
            // Force refresh validation before action
            var issues = ValidateUploadSetupInternal();
            if (issues.Count > 0)
            {
                var message = "Cannot upload:\n\n" + string.Join("\n", issues.Select(i => $"• {i}"));
                EditorUtility.DisplayDialog("Upload Validation Failed", message, "OK");
                SetStatus($"Validation failed: {issues.Count} issues", Color.red);
                return;
            }

            var uploadTarget = _steamConfig.ActiveTarget;
            var depot = uploadTarget.depotConfig.GetEnabledDepots()[_selectedDepotIndex];
            var branch = _cache.branchNames[_selectedBranchIndex];
            var buildPath = GetFullBuildPath(depot);

            Debug.Log($"[BuildPublisher] Starting upload to Steam ({uploadTarget.targetType})");
            Debug.Log($"[BuildPublisher] App ID: {uploadTarget.appId}");
            Debug.Log($"[BuildPublisher] Depot: {depot.depotId} ({depot.displayName})");
            Debug.Log($"[BuildPublisher] Branch: {branch}");
            Debug.Log($"[BuildPublisher] Build path: {buildPath}");

            _isProcessing = true;
            SetStatus($"Uploading {depot.displayName} to Steam...", Color.yellow);
            Repaint();

            try
            {
                var publisher = new SteamPublisher(_steamConfig);
                _liveLog.Clear();

                var progress = new Progress<PublishProgress>(p =>
                {
                    SetStatus(p.Status, Color.yellow);
                    AppendLiveLog(p.LogLine);
                    if (p.LogLine == null)
                        Debug.Log($"[BuildPublisher] {p.Status}");
                    Repaint();
                });

                var result = await publisher.UploadAsync(buildPath, branch, _buildDescription, progress);

                if (result.Success)
                {
                    SetStatus($"✓ {result.Message}", Color.green);
                    Debug.Log($"[BuildPublisher] Upload succeeded: {result.Message}");

                    // Mark as published
                    if (_currentEntry != null)
                    {
                        _currentEntry.MarkPublished("steam", branch, result.BuildId);
                        EditorUtility.SetDirty(_patchNotesData);
                    }

                    // Create Git tag
                    if (_createGitTag && _patchNotesData != null)
                    {
                        var tagName = _mainConfig?.GetGitTag(_patchNotesData.currentVersion) 
                            ?? $"v{_patchNotesData.currentVersion}";

                        Debug.Log($"[BuildPublisher] Creating Git tag: {tagName}");

                        if (GitIntegration.CreateTag(tagName, _buildDescription))
                        {
                            if (_pushGitTag)
                            {
                                GitIntegration.PushTag(tagName);
                            }
                        }
                    }

                    EditorUtility.DisplayDialog("Upload Complete", 
                        $"Build uploaded successfully!\n\nBranch: {branch}\nBuild ID: {result.BuildId ?? "N/A"}", "OK");
                }
                else
                {
                    SetStatus($"✗ {result.Error}", Color.red);
                    Debug.LogError($"[BuildPublisher] Upload failed: {result.Error}");
                    EditorUtility.DisplayDialog("Upload Failed", result.Error, "OK");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"✗ {ex.Message}", Color.red);
                Debug.LogError($"[BuildPublisher] Exception: {ex}");
                EditorUtility.DisplayDialog("Upload Error", ex.Message, "OK");
            }

            _isProcessing = false;
            RefreshGitCache();
            Repaint();
        }

        private async void BuildAndPublish()
        {
            // Force refresh validation before action
            var issues = ValidateUploadSetupInternal();
            // Remove "build folder not found" since we'll create it
            issues.RemoveAll(i => i.Contains("Build folder not found") || i.Contains("Build folder is empty"));

            if (issues.Count > 0)
            {
                var message = "Cannot build & publish:\n\n" + string.Join("\n", issues.Select(i => $"• {i}"));
                EditorUtility.DisplayDialog("Validation Failed", message, "OK");
                SetStatus($"Validation failed: {issues.Count} issues", Color.red);
                return;
            }

            var uploadTarget = _steamConfig.ActiveTarget;
            var depot = uploadTarget.depotConfig.GetEnabledDepots()[_selectedDepotIndex];
            var branch = _cache.branchNames[_selectedBranchIndex];

            Debug.Log($"[BuildPublisher] Starting Build & Publish ({uploadTarget.targetType})");
            Debug.Log($"[BuildPublisher] Depot: {depot.displayName}, Branch: {branch}");

            _isProcessing = true;

            // Step 1: Build
            SetStatus($"[1/2] Building {depot.displayName}...", Color.yellow);
            Repaint();

            try
            {
                var buildPath = GetFullBuildPath(depot);
                var exeName = GetExecutableName(depot.buildTarget);
                var fullPath = Path.Combine(buildPath, exeName);

                if (!Directory.Exists(buildPath))
                {
                    Directory.CreateDirectory(buildPath);
                }

                var scenes = EditorBuildSettings.scenes
                    .Where(s => s.enabled)
                    .Select(s => s.path)
                    .ToArray();

                if (scenes.Length == 0)
                {
                    throw new Exception("No scenes in Build Settings!");
                }

                var buildTarget = DepotConfig.ToUnityBuildTarget(depot.buildTarget);
                var buildTargetGroup = BuildPipeline.GetBuildTargetGroup(buildTarget);

                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = fullPath,
                    target = buildTarget,
                    targetGroup = buildTargetGroup,
                    options = BuildOptions.None,
                    extraScriptingDefines = GetActiveFlavorDefines()
                };

                await Task.Yield();

                var report = BuildPipeline.BuildPlayer(options);

                if (report.summary.result != BuildResult.Succeeded)
                {
                    throw new Exception($"Build failed with {report.summary.totalErrors} errors. Check Console.");
                }

                Debug.Log($"[BuildPublisher] Build succeeded: {report.summary.totalTime}");

                // Cleanup IL2CPP/Burst artifacts before upload
                CleanupBuildArtifacts(buildPath);

                // Step 2: Upload
                SetStatus($"[2/2] Uploading to Steam ({branch})...", Color.yellow);
                Repaint();

                var publisher = new SteamPublisher(_steamConfig);
                _liveLog.Clear();

                var progress = new Progress<PublishProgress>(p =>
                {
                    SetStatus($"[2/2] {p.Status}", Color.yellow);
                    AppendLiveLog(p.LogLine);
                    Repaint();
                });

                var result = await publisher.UploadAsync(buildPath, branch, _buildDescription, progress);

                if (result.Success)
                {
                    var size = report.summary.totalSize / (1024 * 1024);
                    SetStatus($"✓ Build & Publish complete!", Color.green);

                    // Mark as published
                    if (_currentEntry != null)
                    {
                        _currentEntry.MarkPublished("steam", branch, result.BuildId);
                        EditorUtility.SetDirty(_patchNotesData);
                    }

                    // Create Git tag
                    if (_createGitTag && _patchNotesData != null)
                    {
                        var tagName = _mainConfig?.GetGitTag(_patchNotesData.currentVersion) 
                            ?? $"v{_patchNotesData.currentVersion}";

                        if (GitIntegration.CreateTag(tagName, _buildDescription) && _pushGitTag)
                        {
                            GitIntegration.PushTag(tagName);
                        }
                    }

                    EditorUtility.DisplayDialog("Build & Publish Complete", 
                        $"Successfully built and uploaded!\n\n" +
                        $"Build size: {size:F1} MB\n" +
                        $"Branch: {branch}\n" +
                        $"Build ID: {result.BuildId ?? "N/A"}", "OK");
                }
                else
                {
                    throw new Exception($"Upload failed: {result.Error}");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"✗ {ex.Message}", Color.red);
                Debug.LogError($"[BuildPublisher] {ex}");
                EditorUtility.DisplayDialog("Build & Publish Failed", ex.Message, "OK");
            }

            _isProcessing = false;
            RefreshGitCache();
            Repaint();
        }

        /// <summary>
        /// Собрать и залить все настроенные приложения подряд: сначала основное,
        /// затем плейтест, затем демо — те из них, что включены и настроены.
        ///
        /// Порядок не случаен. Основная версия важнее прочих, и если сборка сломалась
        /// на ней, собирать остальные незачем: сбой СБОРКИ означает, что не в порядке
        /// код или ассеты, и следующие флейворы упрутся в ту же ошибку — поэтому он
        /// обрывает очередь. Сбой ЗАЛИВКИ, наоборот, почти всегда временный (сеть,
        /// занятый предыдущим билдом Steam, отвалившийся SteamCMD), поэтому заливка
        /// повторяется до пяти раз с растущей паузой.
        ///
        /// Каждое приложение собирается со своим флейвором: и дефайны, и путь сборки
        /// берутся от активного таргета, поэтому мы переключаем его перед сборкой и
        /// возвращаем исходный в конце — иначе окно осталось бы смотреть на демо.
        /// Депот берём первый включённый у таргета, ветку — его defaultBranch.
        /// </summary>
        private async void BuildAndPublishAll()
        {
            if (_steamConfig == null)
            {
                EditorUtility.DisplayDialog("Build & Upload All", "Steam config is not set.", "OK");
                return;
            }

            var queue = _steamConfig.GetEnabledTargets()
                .Where(t => t.Validate(out _))
                .OrderBy(t => TargetOrder(t.targetType))
                .ToList();

            if (queue.Count == 0)
            {
                EditorUtility.DisplayDialog("Build & Upload All",
                    "Нет ни одного готового приложения: проверьте App ID и депоты в Steam Config.", "OK");
                return;
            }

            var plan = string.Join("\n", queue.Select(t =>
            {
                var d = t.depotConfig.GetEnabledDepots()[0];
                return $"• {t.targetType} — App {t.appId}, {d.displayName} → {BranchOf(t)}";
            }));

            if (!EditorUtility.DisplayDialog("Build & Upload All",
                    $"Собрать и залить подряд ({queue.Count}):\n\n{plan}\n\n" +
                    $"Сбой сборки прервёт очередь, сбой заливки — до {UploadRetries} попыток.",
                    "Поехали", "Отмена"))
                return;

            var originalTarget = _steamConfig.activeBuildTarget;
            var done = new List<string>();
            _isProcessing = true;

            try
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    var appTarget = queue[i];
                    var step = $"[{i + 1}/{queue.Count}] {appTarget.targetType}";
                    var depot = appTarget.depotConfig.GetEnabledDepots()[0];
                    var branch = BranchOf(appTarget);

                    if (string.IsNullOrEmpty(branch))
                        throw new Exception($"{appTarget.targetType}: не задана ветка публикации");

                    // Дефайны флейвора и путь сборки идут от активного таргета
                    _steamConfig.activeBuildTarget = appTarget.targetType;
                    EditorUtility.SetDirty(_steamConfig);
                    RefreshSteamCache();
                    Repaint();

                    Debug.Log($"[BuildPublisher] {step}: {depot.displayName} → {branch} (App {appTarget.appId})");

                    // ── Сборка: сбой обрывает всю очередь ──
                    SetStatus($"{step}: сборка {depot.displayName}...", Color.yellow);
                    Repaint();
                    await Task.Yield();

                    var buildPath = GetFullBuildPath(depot);
                    if (!TryBuildDepot(depot, buildPath, out var buildError))
                        throw new Exception($"{appTarget.targetType}: сборка не удалась.\n{buildError}");

                    // ── Заливка: временные сбои переживаем повторами ──
                    string uploadError = "не начиналась";
                    var uploaded = false;

                    for (int attempt = 1; attempt <= UploadRetries && !uploaded; attempt++)
                    {
                        var suffix = attempt > 1 ? $" (попытка {attempt}/{UploadRetries})" : "";
                        SetStatus($"{step}: заливка в {branch}{suffix}...", Color.yellow);
                        Repaint();

                        var publisher = new SteamPublisher(_steamConfig);
                        _liveLog.Clear();

                        var progress = new Progress<PublishProgress>(p =>
                        {
                            SetStatus($"{step}: {p.Status}", Color.yellow);
                            AppendLiveLog(p.LogLine);
                            Repaint();
                        });

                        PublishResult result = null;
                        try
                        {
                            result = await publisher.UploadAsync(buildPath, branch, _buildDescription, progress);
                        }
                        catch (Exception ex)
                        {
                            uploadError = ex.Message;
                        }

                        if (result != null && result.Success)
                        {
                            uploaded = true;
                            done.Add($"{appTarget.targetType} → {branch} (build {result.BuildId ?? "N/A"})");
                            Debug.Log($"[BuildPublisher] {step}: залито, build {result.BuildId}");

                            if (_currentEntry != null)
                            {
                                _currentEntry.MarkPublished("steam", branch, result.BuildId);
                                EditorUtility.SetDirty(_patchNotesData);
                            }
                            break;
                        }

                        if (result != null) uploadError = result.Error;
                        Debug.LogWarning($"[BuildPublisher] {step}: заливка не прошла ({attempt}/{UploadRetries}): {uploadError}");
                        AppendLiveLog($"! Попытка {attempt} не удалась: {uploadError}");

                        // Пауза растёт: если Steam ещё занят предыдущим билдом,
                        // частые повторы только продлевают очередь
                        if (attempt < UploadRetries)
                            await Task.Delay(attempt * 5000);
                    }

                    if (!uploaded)
                        throw new Exception($"{appTarget.targetType}: заливка не удалась за {UploadRetries} попыток.\n{uploadError}");
                }

                // Тег ставим один на всю пачку — версия у всех приложений общая
                if (_createGitTag && _patchNotesData != null)
                {
                    var tagName = _mainConfig?.GetGitTag(_patchNotesData.currentVersion)
                        ?? $"v{_patchNotesData.currentVersion}";

                    if (GitIntegration.CreateTag(tagName, _buildDescription) && _pushGitTag)
                        GitIntegration.PushTag(tagName);
                }

                SetStatus($"✓ Залито приложений: {done.Count}", Color.green);
                EditorUtility.DisplayDialog("Build & Upload All",
                    "Готово:\n\n" + string.Join("\n", done), "OK");
            }
            catch (Exception ex)
            {
                SetStatus($"✗ {ex.Message}", Color.red);
                Debug.LogError($"[BuildPublisher] Build & Upload All: {ex}");

                var doneText = done.Count > 0
                    ? "\n\nУспели залить:\n" + string.Join("\n", done)
                    : "\n\nЗалить не успели ничего.";
                EditorUtility.DisplayDialog("Build & Upload All — остановлено", ex.Message + doneText, "OK");
            }
            finally
            {
                _steamConfig.activeBuildTarget = originalTarget;
                EditorUtility.SetDirty(_steamConfig);
                RefreshSteamCache();
                _isProcessing = false;
                RefreshGitCache();
                Repaint();
            }
        }

        /// <summary>Сколько раз пробуем залить, прежде чем сдаться.</summary>
        private const int UploadRetries = 5;

        /// <summary>Очередь: основное приложение первым, демо последним.</summary>
        private static int TargetOrder(SteamBuildTargetType type) => type switch
        {
            SteamBuildTargetType.Main => 0,
            SteamBuildTargetType.Playtest => 1,
            SteamBuildTargetType.Demo => 2,
            _ => 3
        };

        /// <summary>Ветка публикации таргета: своя, если задана, иначе первая из списка.</summary>
        private static string BranchOf(SteamAppTarget target)
        {
            if (!string.IsNullOrEmpty(target.defaultBranch)) return target.defaultBranch;
            return target.branches != null && target.branches.Count > 0 ? target.branches[0].name : null;
        }

        /// <summary>
        /// Собрать один депот. Не бросает: вызывающий сам решает, что делать со сбоем.
        /// </summary>
        private bool TryBuildDepot(DepotEntry depot, string buildPath, out string error)
        {
            error = null;
            try
            {
                if (!Directory.Exists(buildPath)) Directory.CreateDirectory(buildPath);

                var scenes = EditorBuildSettings.scenes
                    .Where(s => s.enabled)
                    .Select(s => s.path)
                    .ToArray();

                if (scenes.Length == 0)
                {
                    error = "No scenes in Build Settings!";
                    return false;
                }

                var buildTarget = DepotConfig.ToUnityBuildTarget(depot.buildTarget);
                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = Path.Combine(buildPath, GetExecutableName(depot.buildTarget)),
                    target = buildTarget,
                    targetGroup = BuildPipeline.GetBuildTargetGroup(buildTarget),
                    options = BuildOptions.None,
                    extraScriptingDefines = GetActiveFlavorDefines()
                };

                var report = BuildPipeline.BuildPlayer(options);
                if (report.summary.result != BuildResult.Succeeded)
                {
                    var messages = report.steps
                        .SelectMany(s => s.messages)
                        .Where(m => m.type == UnityEngine.LogType.Error)
                        .Take(3)
                        .Select(m => m.content);
                    error = $"{report.summary.totalErrors} errors. Check Console.\n{string.Join("\n", messages)}";
                    return false;
                }

                Debug.Log($"[BuildPublisher] Build succeeded: {report.summary.totalTime}");
                CleanupBuildArtifacts(buildPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private void SetStatus(string message, Color color)
        {
            _statusMessage = message;
            _statusColor = color;
            Repaint();
        }

        private async void CheckSteamAuthAsync()
        {
            if (_steamConfig == null)
            {
                EditorUtility.DisplayDialog("Steam Auth Check", "Steam config not set.", "OK");
                return;
            }

            _isProcessing = true;
            SetStatus("Checking Steam authentication...", Color.yellow);
            Repaint();

            try
            {
                var publisher = new SteamPublisher(_steamConfig);
                _liveLog.Clear();
                var progress = new Progress<PublishProgress>(p =>
                {
                    SetStatus(p.Status, Color.yellow);
                    AppendLiveLog(p.LogLine);
                    Repaint();
                });

                var result = await publisher.CheckAuthenticationAsync(progress);
                if (result.Success)
                {
                    SetStatus("✓ Steam authentication OK", Color.green);
                    EditorUtility.DisplayDialog("Steam Auth Check", result.Message ?? "Authentication OK", "OK");
                }
                else
                {
                    SetStatus($"✗ {result.Error}", Color.red);
                    EditorUtility.DisplayDialog("Steam Auth Check", result.Error ?? "Authentication failed.", "OK");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"✗ {ex.Message}", Color.red);
                EditorUtility.DisplayDialog("Steam Auth Check", ex.Message, "OK");
            }
            finally
            {
                _isProcessing = false;
                Repaint();
            }
        }

        #endregion
    }

    public class EditorInputDialog : EditorWindow
    {
        private string _value = "";
        private string _message;
        private bool _isPassword;
        private bool _confirmed;

        public static string Show(string title, string message, string defaultValue = "", bool isPassword = false)
        {
            var instance = CreateInstance<EditorInputDialog>();
            instance.titleContent = new GUIContent(title);
            instance._message = message;
            instance._value = defaultValue;
            instance._isPassword = isPassword;
            instance.minSize = new Vector2(350, 100);
            instance.maxSize = new Vector2(400, 120);
            
            instance.ShowModalUtility();
            
            return instance._confirmed ? instance._value : null;
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField(_message, EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space(5);
            
            GUI.SetNextControlName("InputField");
            _value = _isPassword ? EditorGUILayout.PasswordField(_value) : EditorGUILayout.TextField(_value);
            EditorGUI.FocusTextInControl("InputField");

            EditorGUILayout.Space(10);
            
            EditorGUILayout.BeginHorizontal();
            
            if (GUILayout.Button("OK") || 
                (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return))
            {
                _confirmed = true;
                Close();
            }
            
            if (GUILayout.Button("Cancel")) Close();
            
            EditorGUILayout.EndHorizontal();
        }
    }
}
