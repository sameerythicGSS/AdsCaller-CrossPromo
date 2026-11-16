using System;
using UnityEngine;

public partial class AdsCallerSalon
{
    // Runtime authority is private. Read the mediator on every request, so script
    // execution order cannot leave a stale public pause value in the provider.
    private bool _pauseAppOpen;
    private SalonInterstitialAd appOpenAdUI;
    private AdsShowSession appOpenSession;
    private int currentAppOpenIndex = -1;
    private int[] appOpenImageIndices;
    private float lastAppOpen = -Mathf.Infinity;
    private float appOpenStartedAt;
    private bool launchHandled;
    private bool hadBackground;
    private float backgroundAt;
    private bool backgroundBlocked;
    private bool suppressNextAppOpenResume;
    private bool appPaused;
    private bool appFocused = true;
    private bool lifecycleStarted;
    public bool IsAppOpenShowing => appOpenAdUI != null && appOpenAdUI.gameObject.activeInHierarchy;
    public event Action OnAppOpenOpened;
    public event Action OnAppOpenClosed;
    public event Action<int> OnAppOpenClicked;

    private bool AppOpenPaused()
    {
        _pauseAppOpen = AdsMediator.TryGetInstance(out var mediator) && mediator._pauseAppOpen;
        return _pauseAppOpen;
    }

    private bool AppOpenRouteAllowed()
    {
        if (!AdsMediator.TryGetInstance(out var mediator)) return true;
        return mediator.adsMode != EnumsJar_Salon.AdsMode.None &&
            (mediator.useAdvancedRouting ? mediator.appOpenProvider == AdsProviderKind.CrossPromo :
                mediator.adsMode == EnumsJar_Salon.AdsMode.CrossPromo);
    }

    private AdAvailability GetAppOpenAvailability()
    {
        string reason = null;
        var state = AdAvailabilityState.NotReady;
        if (config == null) { state = AdAvailabilityState.ProviderUnavailable; reason = "AdsConfiguration is missing"; }
        else if (!isActiveAndEnabled || !config.canInitialize || !config.canShowAppOpen || AreAdsRemoved || AdsMediator.IsAdsRemoved() || AppOpenPaused())
        { state = AdAvailabilityState.Disabled; reason = "AppOpen is disabled, paused, or ads were removed"; }
        else if (AdsFullscreenCoordinator.IsBusy) reason = "another fullscreen ad is active";
        else if (!ArePrefabsLoaded || !isInitialized || interstitialAdUI == null)
        { state = AdAvailabilityState.Loading; reason = "CrossPromo UI or catalog is loading"; }
        else if (Time.realtimeSinceStartup - lastAppOpen < Mathf.Max(0, config.delayBetweenAppopen)) reason = "AppOpen cooldown is active";
        else if (Time.realtimeSinceStartup - AdsFullscreenCoordinator.LastReleasedAt < Mathf.Max(0, config.fullscreenResumeSuppressionSeconds)) reason = "a fullscreen ad just ended";
        else if (!TryFindAppOpenImage(false, out _, out _)) reason = "no AppOpen image is ready";
        else state = AdAvailabilityState.Ready;
        return new AdAvailability(OutAdFormat.AppOpen, state, reason);
    }

    // Reuse catalog creatives while keeping all rotation state separate.
    private bool TryFindAppOpenImage(bool advance, out int gameIndex, out Sprite sprite)
    {
        gameIndex = -1;
        sprite = null;
        if (runtimeCatalog == null || runtimeCatalog.Count == 0) return false;
        if (appOpenImageIndices == null || appOpenImageIndices.Length != runtimeCatalog.Count)
            appOpenImageIndices = new int[runtimeCatalog.Count];
        int start = config.appOpenSequence == EnumsJar_Salon.AdSequenceType.Sequential || !advance
            ? (currentAppOpenIndex + 1) % runtimeCatalog.Count : UnityEngine.Random.Range(0, runtimeCatalog.Count);
        for (int i = 0; i < runtimeCatalog.Count; i++)
        {
            int index = (start + i) % runtimeCatalog.Count;
            var entry = runtimeCatalog[index];
            var images = entry.gameInterstitialImages;
            if (images == null || images.Count == 0) continue;
            int first = entry.gameImageSequence == EnumsJar_Salon.AdSequenceType.Random && advance
                ? UnityEngine.Random.Range(0, images.Count) : appOpenImageIndices[index] % images.Count;
            for (int j = 0; j < images.Count; j++)
            {
                int imageIndex = (first + j) % images.Count;
                if (images[imageIndex] == null) continue;
                gameIndex = index;
                sprite = images[imageIndex];
                if (advance) appOpenImageIndices[index] = (imageIndex + 1) % images.Count;
                return true;
            }
        }
        return false;
    }

    public void ShowAppOpen() => ShowAppOpen(null);

    public void ShowAppOpen(Action<AdShowOutcome> onResult)
    {
        var availability = GetAppOpenAvailability();
        if (!availability.CanShow)
        {
            var result = AdsFullscreenCoordinator.IsBusy ? AdShowResult.Busy :
                availability.State == AdAvailabilityState.Disabled ? AdShowResult.Disabled : AdShowResult.NotReady;
            AdsShowSession.InvokeSafely(() => onResult?.Invoke(new AdShowOutcome(result, OutAdFormat.AppOpen, AdsProviderKind.CrossPromo, availability.Reason)));
            return;
        }
        if (!AdsShowSession.TryBegin(OutAdFormat.AppOpen, AdsProviderKind.CrossPromo, null, onResult, out var session)) return;
        appOpenSession = session;
        try
        {
            if (!TryFindAppOpenImage(true, out int index, out Sprite sprite))
            { CloseAppOpen(AdShowResult.NotReady, "AppOpen creative disappeared"); return; }
            if (appOpenAdUI == null)
            {
                // The loaded interstitial template is inactive. Cloning it keeps
                // Addressables keys, portrait/landscape layout and prefab wiring intact.
                appOpenAdUI = Instantiate(interstitialAdUI, transform);
                appOpenAdUI.name = "SalonAds_AppOpen";
                appOpenAdUI.ConfigureAppOpen(HandleAppOpenClicked, HandleAppOpenHidden);
            }
            currentAppOpenIndex = index;
            appOpenAdUI.closeButtonDelay = Mathf.Max(0, config.appOpenCloseButtonDelay);
            appOpenAdUI.gameObject.SetActive(true);
            appOpenAdUI.SetupImage(sprite); // AppOpen closes directly; no interstitial store-arrow policy.
            lastAppOpen = Time.realtimeSinceStartup;
            launchHandled = true;
            session.Open();
            AdsShowSession.InvokeSafely(() => AdsAnalytics.LogEvent(string.Format(config.showEventFormat, "appopen",
                (runtimeCatalog[index].gameName ?? "unknown").ToLowerInvariant().Trim().Replace(" ", "_"))));
            AdsShowSession.InvokeSafely(() => OnAppOpenOpened?.Invoke());
        }
        catch (Exception error) { CloseAppOpen(AdShowResult.Failed, error.Message); }
    }

    private void HandleAppOpenClicked()
    {
        AdsShowSession.InvokeSafely(() => OnAppOpenClicked?.Invoke(currentAppOpenIndex));
        ProcessAdClick(currentAppOpenIndex, EnumsJar_Salon.AdPlacementType.AppOpen);
    }

    private void HandleAppOpenHidden() => CloseAppOpen(AdShowResult.Closed, "AppOpen closed");

    private void CloseAppOpen(AdShowResult result, string reason)
    {
        var session = appOpenSession;
        appOpenSession = null;
        if (appOpenAdUI != null && appOpenAdUI.gameObject.activeSelf) appOpenAdUI.gameObject.SetActive(false);
        if (session == null) return;
        session.Complete(result, reason);
        if (session.DidOpen) AdsShowSession.InvokeSafely(() => OnAppOpenClosed?.Invoke());
    }

    private void Update()
    {
        if (!lifecycleStarted) { lifecycleStarted = true; appOpenStartedAt = Time.realtimeSinceStartup; }
        if (config == null) return;
        if (IsAppOpenShowing && (!config.canShowAppOpen || !config.canInitialize || AreAdsRemoved || AdsMediator.IsAdsRemoved()))
            CloseAppOpen(AdShowResult.Disabled, "AppOpen disabled while showing");
        if (launchHandled || !config.canShowAppOpen || !config.showAppOpenOnLaunch || config.AppOpenStrategy == 2) return;
        float elapsed = Time.realtimeSinceStartup - appOpenStartedAt;
        if (elapsed > Mathf.Max(config.appOpenInitialDelaySeconds, config.appOpenLaunchWindowSeconds)) { launchHandled = true; return; }
        if (hadBackground || elapsed < Mathf.Max(0, config.appOpenInitialDelaySeconds) || !AppOpenRouteAllowed() || AppOpenPaused()) return;
        if (config.AppOpenStrategy == 0 && PlayerPrefs.GetInt("UserEnteredGameplay", 0) <= 1) { launchHandled = true; return; }
        if (GetAppOpenAvailability().CanShow) ShowAppOpen();
    }

    private void OnApplicationPause(bool paused) { appPaused = paused; HandleAppState(appPaused || !appFocused); }
    private void OnApplicationFocus(bool focused) { appFocused = focused; HandleAppState(appPaused || !appFocused); }

    private void HandleAppState(bool background)
    {
        if (background)
        {
            if (hadBackground) return;
            hadBackground = true;
            backgroundAt = Time.realtimeSinceStartup;
            backgroundBlocked = AdsFullscreenCoordinator.IsBusy || AppOpenPaused();
            launchHandled = true; // Never defer a cold-start request across a background trip.
            return;
        }
        if (!hadBackground) return;
        hadBackground = false;
        bool suppressed = suppressNextAppOpenResume;
        suppressNextAppOpenResume = false;
        if (config == null || !config.showAppOpenOnResume || backgroundBlocked || suppressed || AppOpenPaused() || !AppOpenRouteAllowed()) return;
        if (Time.realtimeSinceStartup - backgroundAt < Mathf.Max(0, config.minimumBackgroundSeconds)) return;
        // A missed resume is skipped. It must never appear later during gameplay.
        if (GetAppOpenAvailability().CanShow) ShowAppOpen();
    }
}
