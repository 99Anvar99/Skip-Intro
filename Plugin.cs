#nullable enable
using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Skip_Intro;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "com.mister9982.gamblewithyourfriends.skipintro";
    public const string PluginName = "Skip Intro";
    public const string PluginVersion = "1.0.0";

    private const string MainMenuSceneName = "MainMenuScene";
    private const string NetworkSetupSceneName = "NetworkSetupScene";
    private const float StartupFocusRetryIntervalSeconds = 0.15f;

    internal new static ManualLogSource Logger { get; private set; } = null!;
    internal static Plugin Instance { get; private set; } = null!;
    internal static bool IsActive => Instance != null && !Instance._finished;

    private ConfigEntry<float> _skipTimeout = null!;
    private ConfigEntry<bool> _forceWindowFocus = null!;
    private ConfigEntry<float> _startupFocusRetrySeconds = null!;

    private Harmony? _harmony;
    private Coroutine? _queuedSkip;
    private Coroutine? _timeoutSkip;
    private Coroutine? _startupFocusAndSkip;
    private bool _finished;
    private int _lastSkipFrame = -1;
    private bool _loadRequested;
    private bool _originalRunInBackground;
    private bool _runInBackgroundChanged;

    private void Awake()
    {
        Instance = this;
        Logger = base.Logger;

        BindConfig();
        EnableStartupBackgroundExecution();

        _harmony = new Harmony(PluginGuid);
        SkipIntroPatcher.Apply(_harmony);

        SceneManager.sceneLoaded += OnSceneLoaded;
        _startupFocusAndSkip = StartCoroutine(StartupFocusAndSkipRoutine());

        Logger.LogInfo($"{PluginName} v{PluginVersion} loaded and initiated!");
        HandleScene(SceneManager.GetActiveScene(), "initial scene");
    }

    private void OnDestroy()
    {
        Finish("Plugin destroyed");

        if (ReferenceEquals(Instance, this))
            Instance = null!;
    }

    private void BindConfig()
    {
        _skipTimeout = Config.Bind(
            "General",
            "SkipTimeoutSeconds",
            0f,
            "Seconds to wait before retrying if the first skip attempt cannot find a load target.");

        _forceWindowFocus = Config.Bind(
            "General",
            "ForceWindowFocusOnStartup",
            true,
            "Bring the game window to the foreground during startup so splash skipping works without a click/key press.");

        _startupFocusRetrySeconds = Config.Bind(
            "General",
            "StartupFocusRetrySeconds",
            8f,
            "How long to retry startup window focus while splash scenes are being skipped.");
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode _) => HandleScene(scene, "scene loaded");

    private void HandleScene(Scene scene, string reason)
    {
        _loadRequested = false;

        if (IsNetworkSetupScene(scene))
        {
            Finish("Network setup reached; game auth/startup flow is now running");
            return;
        }

        if (IsMainMenuScene(scene))
        {
            Finish("Main menu reached; no auth changes were applied");
            return;
        }

        QueueSkip(reason);
    }

    private IEnumerator StartupFocusAndSkipRoutine()
    {
        float endTime = Time.realtimeSinceStartup + Mathf.Max(0f, _startupFocusRetrySeconds.Value);

        while (IsActive && Time.realtimeSinceStartup < endTime)
        {
            Application.runInBackground = true;

            if (_forceWindowFocus.Value && !Application.isFocused)
                StartupWindowFocus.TryBringCurrentProcessToFront();

            QueueSkip("startup retry");

            yield return new WaitForSecondsRealtime(StartupFocusRetryIntervalSeconds);
        }

        _startupFocusAndSkip = null;
    }

    internal static void QueueSkipFromPatch(string reason)
    {
        if (IsActive)
            Instance.QueueSkip(reason);
    }

    private void QueueSkip(string reason)
    {
        if (!IsActive || _loadRequested)
            return;

        StopRunningCoroutine(ref _queuedSkip);
        StopRunningCoroutine(ref _timeoutSkip);

        _queuedSkip = StartCoroutine(SkipAfterFrameEnd(reason));
    }

    private IEnumerator SkipAfterFrameEnd(string reason)
    {
        yield return new WaitForEndOfFrame();
        _queuedSkip = null;

        if (!IsActive)
            yield break;

        if (!TrySkipCurrentIntro(reason))
            _timeoutSkip = StartCoroutine(TimeoutSkip(Mathf.Max(0f, _skipTimeout.Value)));
    }

    private IEnumerator TimeoutSkip(float timeoutSeconds)
    {
        yield return new WaitForSecondsRealtime(timeoutSeconds);
        _timeoutSkip = null;

        if (!IsActive)
            yield break;

        Logger.LogWarning($"Skip retry reached after {timeoutSeconds:0.###}s; trying startup setup again.");
        TrySkipCurrentIntro("timeout fallback");
    }

    internal static bool TrySkipCurrentIntro(string reason)
    {
        if (!IsActive)
            return false;

        if (Instance._loadRequested)
            return true;

        Scene active = SceneManager.GetActiveScene();
        if (IsNetworkSetupScene(active))
        {
            Instance.Finish("Network setup already active");
            return true;
        }

        if (IsMainMenuScene(active))
        {
            Instance.Finish("Main menu already active");
            return true;
        }

        if (Instance._lastSkipFrame == Time.frameCount)
            return true;

        Instance._lastSkipFrame = Time.frameCount;

        if (TryLoadNetworkSetupDirectly(active, reason))
            return true;

        if (TryLoadNextBuildIndex(active, reason))
            return true;

        if (TryUseGameSceneSkipper(active, reason))
            return true;

        Logger.LogWarning($"Cannot skip '{active.name}': no valid startup scene target found.");
        return false;
    }

    private static bool TryLoadNetworkSetupDirectly(Scene active, string reason)
    {
        if (!Application.CanStreamedLevelBeLoaded(NetworkSetupSceneName))
            return false;

        Instance._loadRequested = true;
        Logger.LogInfo($"Loading '{NetworkSetupSceneName}' directly from '{active.name}'. Reason: {reason}");
        SceneManager.LoadScene(NetworkSetupSceneName);
        return true;
    }

    private static bool TryLoadNextBuildIndex(Scene active, string reason)
    {
        int next = active.buildIndex + 1;
        if ((uint)next >= (uint)SceneManager.sceneCountInBuildSettings)
            return false;

        Instance._loadRequested = true;
        Logger.LogInfo($"Advancing from '{active.name}' to build index {next}. Reason: {reason}");
        SceneManager.LoadScene(next);
        return true;
    }

    private static bool TryUseGameSceneSkipper(Scene active, string reason)
    {
        var (skipperType, skipScene) = SkipIntroPatcher.CachedSceneSkipper;
        if (skipperType == null || skipScene == null)
            return false;

        foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(skipperType))
        {
            if (!BelongsToScene(obj, active))
                continue;

            SkipIntroPatcher.PrepareSceneSkipper(obj);
            Instance._loadRequested = true;
            skipScene.Invoke(obj, Array.Empty<object>());

            Logger.LogInfo($"Skipped '{active.name}' via SceneSkipper. Reason: {reason}");
            return true;
        }

        return false;
    }

    internal void Finish(string reason)
    {
        if (_finished)
            return;

        _finished = true;

        SceneManager.sceneLoaded -= OnSceneLoaded;
        StopRunningCoroutine(ref _queuedSkip);
        StopRunningCoroutine(ref _timeoutSkip);
        StopRunningCoroutine(ref _startupFocusAndSkip);

        _harmony?.UnpatchSelf();
        _harmony = null;

        RestoreRunInBackground();
        Logger.LogInfo($"{reason}. Intro patches removed.");
    }

    internal static bool IsMainMenuScene(Scene scene) =>
        string.Equals(scene.name, MainMenuSceneName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsNetworkSetupScene(Scene scene) =>
        string.Equals(scene.name, NetworkSetupSceneName, StringComparison.OrdinalIgnoreCase);

    private static bool BelongsToScene(UnityEngine.Object obj, Scene scene)
    {
        return obj switch
        {
            Component component => component.gameObject.scene.handle == scene.handle,
            GameObject gameObject => gameObject.scene.handle == scene.handle,
            _ => false,
        };
    }

    private void StopRunningCoroutine(ref Coroutine? coroutine)
    {
        if (coroutine == null)
            return;

        StopCoroutine(coroutine);
        coroutine = null;
    }

    private void EnableStartupBackgroundExecution()
    {
        _originalRunInBackground = Application.runInBackground;
        if (_originalRunInBackground)
            return;

        Application.runInBackground = true;
        _runInBackgroundChanged = true;
    }

    private void RestoreRunInBackground()
    {
        if (!_runInBackgroundChanged)
            return;

        Application.runInBackground = _originalRunInBackground;
        _runInBackgroundChanged = false;
    }
}

internal static class SkipIntroPatcher
{
    internal static (Type? Type, MethodInfo? SkipScene) CachedSceneSkipper { get; private set; }

    private static FieldInfo? _ignoreInputField;
    private static FieldInfo? _isSkippingField;
    private static FieldInfo? _transitionDurationField;

    private static readonly (string TypeName, string MethodName, string? Prefix, string? Postfix)[] PatchDefs =
    [
        ("OfflineSplashCoinFlip", "Awake", nameof(OfflineSplashCoinFlipAwakePrefix), null),
        ("SceneSkipper", "Start", nameof(SceneSkipperStartPrefix), null),
        ("SceneSkipper", "OnSceneLoaded", null, nameof(SceneSkipperOnSceneLoadedPostfix)),
        ("SceneSkipper", "SkipSceneRoutine", nameof(SceneSkipperRoutinePrefix), null),
    ];

    internal static void Apply(Harmony harmony)
    {
        Type? skipperType = AccessTools.TypeByName("SceneSkipper");

        CachedSceneSkipper = (skipperType, skipperType == null ? null : AccessTools.Method(skipperType, "SkipScene"));
        _ignoreInputField = skipperType == null ? null : AccessTools.Field(skipperType, "ignoreInput");
        _isSkippingField = skipperType == null ? null : AccessTools.Field(skipperType, "_isSkipping");
        _transitionDurationField = skipperType == null ? null : AccessTools.Field(skipperType, "transitionDuration");

        foreach (var (typeName, methodName, prefix, postfix) in PatchDefs)
            Patch(harmony, typeName, methodName, prefix, postfix);
    }

    private static void Patch(
        Harmony harmony,
        string typeName,
        string methodName,
        string? prefix,
        string? postfix)
    {
        Type? type = AccessTools.TypeByName(typeName);
        MethodInfo? method = type == null ? null : AccessTools.Method(type, methodName);

        if (type == null || method == null)
        {
            Plugin.Logger.LogWarning($"Patch target not found: {typeName}.{methodName}; skipping.");
            return;
        }

        HarmonyMethod? pre = prefix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(SkipIntroPatcher), prefix));
        HarmonyMethod? post = postfix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(SkipIntroPatcher), postfix));

        harmony.Patch(method, pre, post);
        Plugin.Logger.LogInfo($"Patched {typeName}.{methodName}.");
    }

    private static bool OfflineSplashCoinFlipAwakePrefix() => !Plugin.IsActive;

    private static bool SceneSkipperStartPrefix(object __instance)
    {
        if (!Plugin.IsActive)
            return true;

        if (Plugin.IsNetworkSetupScene(SceneManager.GetActiveScene()))
        {
            Plugin.Instance.Finish("Network setup SceneSkipper reached; game auth flow is now running");
            return true;
        }

        PrepareSceneSkipper(__instance);
        Plugin.QueueSkipFromPatch("SceneSkipper.Start");
        return false;
    }

    private static void SceneSkipperOnSceneLoadedPostfix(Scene scene)
    {
        if (!Plugin.IsActive)
            return;

        if (Plugin.IsNetworkSetupScene(scene))
        {
            Plugin.Instance.Finish("Network setup reached via SceneSkipper.OnSceneLoaded");
            return;
        }

        if (Plugin.IsMainMenuScene(scene))
        {
            Plugin.Instance.Finish("Main menu reached via SceneSkipper.OnSceneLoaded");
            return;
        }

        Plugin.QueueSkipFromPatch("SceneSkipper.OnSceneLoaded");
    }

    private static bool SceneSkipperRoutinePrefix(object __instance, ref IEnumerator __result)
    {
        if (!Plugin.IsActive)
            return true;

        __result = ImmediateSkipRoutine(__instance);
        return false;
    }

    private static IEnumerator ImmediateSkipRoutine(object skipper)
    {
        yield return new WaitForEndOfFrame();

        if (!Plugin.IsActive)
            yield break;

        PrepareSceneSkipper(skipper);
        Plugin.TrySkipCurrentIntro("SceneSkipper.SkipSceneRoutine");
    }

    internal static void PrepareSceneSkipper(object skipper)
    {
        _ignoreInputField?.SetValue(skipper, false);
        _isSkippingField?.SetValue(skipper, false);
        _transitionDurationField?.SetValue(skipper, 0f);
    }
}

internal static class StartupWindowFocus
{
    private const int SwShow = 5;
    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    internal static bool TryBringCurrentProcessToFront()
    {
        if (Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor))
            return false;

        try
        {
            IntPtr window = FindCurrentProcessWindow();
            if (window == IntPtr.Zero)
                return false;

            ShowWindow(window, IsIconic(window) ? SwRestore : SwShow);
            BringWindowToTop(window);
            SetActiveWindow(window);
            SetFocus(window);

            return SetForegroundWindow(window);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogDebug($"Startup window focus failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static IntPtr FindCurrentProcessWindow()
    {
        using Process process = Process.GetCurrentProcess();
        process.Refresh();

        if (process.MainWindowHandle != IntPtr.Zero)
            return process.MainWindowHandle;

        int processId = process.Id;
        IntPtr shellWindow = GetShellWindow();
        IntPtr result = IntPtr.Zero;

        EnumWindows((window, _) =>
        {
            if (window == shellWindow || !IsWindowVisible(window))
                return true;

            GetWindowThreadProcessId(window, out int windowProcessId);
            if (windowProcessId != processId)
                return true;

            result = window;
            return false;
        }, IntPtr.Zero);

        return result;
    }
}
