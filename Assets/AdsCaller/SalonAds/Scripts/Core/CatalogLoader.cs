using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json;

[Serializable]
public class RemoteGameEntry
{
    public string gameName;
    public string packageName;
    public string asin;

    public string bannerImages;

    public string interstitialImages;
    public string interstitialVideos;

    public string rewardedImages;
    public string rewardedVideos;

    public string bigbannerImage;
    public string popImages;

    public string Screenorientation;
}

[Serializable]
public class CrossPromoEntry
{
    public string packageName;
    public List<string> asins;
}

/// <summary>
/// Handles downloading and caching cross-promo game catalogs and their associated ad media.
/// </summary>
public class CatalogLoader : MonoBehaviour
{
    public static CatalogLoader Instance;

    #region Inspector Configurations

    [Header("Local Backup Catalog")]
    public GameCatalog localCatalog;

    [Header("Google Sheet JSON URLs")]
    public string sheet1CrossPromoURL;
    public string sheet2GameDataURL;

    [Header("Game Settings")]
    public bool isPortrait = true;

    [Header("Video Caching Settings")]
    public EnumsJar_Salon.VideoCacheMode videoCacheMode = EnumsJar_Salon.VideoCacheMode.LazyLoadOnShow;

    [Header("Video Priority Settings")]
    [Tooltip("If true, searches for remote Interstitial URLs first. If false, searches local VideoClips first.")]
    public bool prioritizeRemoteInterstitial = true;

    [Tooltip("If true, searches for remote Rewarded URLs first. If false, searches local VideoClips first.")]
    public bool prioritizeRemoteRewarded = true;

    [Tooltip("If remote data is missing videos, allow it to pull local VideoClips from the local backup catalog instead of failing.")]
    public bool allowLocalVideoFallback = true;

    #endregion

    #region Runtime Data

    public List<GameAdEntry> runtimeCatalog = new List<GameAdEntry>();
    private List<GameAdEntry> tempRemoteCatalog = new List<GameAdEntry>();

    [HideInInspector]
    public bool IsCatalogReady { get; private set; } = false;

    /// <summary>
    /// True after the remote catalog request has either been applied or definitively failed.
    /// IsCatalogReady can be true earlier because the local fallback is usable immediately.
    /// </summary>
    public bool IsRemoteLoadComplete { get; private set; } = false;

    #endregion

    #region Initialization

    private void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);

            Logger.Note("Initializing RemoteGameCatalogLoader with local backup catalog data.");

            runtimeCatalog = new List<GameAdEntry>(localCatalog.gameEntries);
            IsCatalogReady = true;

            if (AdsCallerSalon.Instance != null)
            {
                AdsCallerSalon.Instance.CheckAndInitialize();
            }

            lastReachability = Application.internetReachability;
            BeginRemoteLoad();
        }
        else
        {
            Destroy(gameObject);
        }
    }

    // Recovery belongs to this persistent loader; it never replays a successful catalog.
    private bool remoteLoadInProgress;
    private bool remoteCatalogApplied;
    private bool loaderDestroyed;
    private readonly CancellationTokenSource cacheLifetime = new CancellationTokenSource();
    private bool retryOnCompletion;
    private int remoteFailures;
    private float nextRemoteRetry;
    private NetworkReachability lastReachability;
    private readonly HashSet<CatalogRequest> ownedRequests = new HashSet<CatalogRequest>();

    private sealed class CatalogRequest : IDisposable
    {
        public readonly UnityWebRequest Request;
        private readonly CatalogLoader owner;
        private bool disposed;
        public CatalogRequest(CatalogLoader owner, UnityWebRequest request)
        {
            this.owner = owner;
            Request = request;
            owner.ownedRequests.Add(this);
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owner.ownedRequests.Remove(this);
            Request.Dispose();
        }
    }

    private CatalogRequest OwnRequest(UnityWebRequest request) => new CatalogRequest(this, request);

    private bool HasRemoteURLs => !string.IsNullOrWhiteSpace(sheet1CrossPromoURL) &&
                                  !string.IsNullOrWhiteSpace(sheet2GameDataURL);

    private void Update()
    {
        if (!remoteCatalogApplied && !loaderDestroyed)
            CheckRemoteRecovery(Application.internetReachability, Time.realtimeSinceStartup);
    }

    private void CheckRemoteRecovery(NetworkReachability reachability, float now)
    {
        if (Instance != this || loaderDestroyed || remoteCatalogApplied || !HasRemoteURLs) return;
        bool reconnected = lastReachability == NetworkReachability.NotReachable &&
                           reachability != NetworkReachability.NotReachable;
        lastReachability = reachability;
        if (reconnected)
        {
            nextRemoteRetry = now;
            retryOnCompletion = remoteLoadInProgress;
        }
        if (!remoteLoadInProgress && reachability != NetworkReachability.NotReachable && now >= nextRemoteRetry)
            BeginRemoteLoad();
    }

    private void OnApplicationPause(bool paused)
    {
        if (!paused && !remoteCatalogApplied) nextRemoteRetry = 0;
    }

    private void OnApplicationFocus(bool focused)
    {
        if (focused && !remoteCatalogApplied) nextRemoteRetry = 0;
    }

    private void FinishRemoteLoad()
    {
        remoteLoadInProgress = false;
        // Preserve the existing contract: the FIRST attempt has finished, even if fallback was used.
        IsRemoteLoadComplete = true;
        if (loaderDestroyed) return;
        if (!remoteCatalogApplied)
        {
            remoteFailures = Math.Min(remoteFailures + 1, 5);
            nextRemoteRetry = retryOnCompletion ? 0 : Time.realtimeSinceStartup +
                Mathf.Min(30f, 2f * Mathf.Pow(2f, remoteFailures - 1));
        }
        retryOnCompletion = false;
        Logger.Note("[CatalogLoader] Remote catalog loading finished.");
    }

    private void DisposeCatalogRequests()
    {
        // Disposing may resume an await synchronously, so iterate a stable copy.
        foreach (var request in ownedRequests.ToArray()) request.Dispose();
    }

    private void OnDestroy()
    {
        loaderDestroyed = true;
        cacheLifetime.Cancel();
        cacheLifetime.Dispose();
        DisposeCatalogRequests();
        if (Instance == this) Instance = null;
    }

    private void BeginRemoteLoad()
    {
        if (loaderDestroyed || remoteLoadInProgress || remoteCatalogApplied || !isActiveAndEnabled) return;
        if (!HasRemoteURLs) { IsRemoteLoadComplete = true; return; }
        remoteLoadInProgress = true;
        RunRemoteLoadAsync();
    }

    private async void RunRemoteLoadAsync()
    {
        try { await LoadCatalogAsync(); }
        catch (Exception e)
        {
            if (!loaderDestroyed) Logger.Error($"[CatalogLoader] Unexpected remote catalog failure: {e.Message}\n{e.StackTrace}");
        }
        finally { FinishRemoteLoad(); }
    }

    #endregion

    #region Catalog Loading

    /// <summary>
    /// Fetches the mapping and game data sheets, filters for the current package, and triggers image caching.
    /// </summary>
    private async Awaitable LoadCatalogAsync()
    {
        using var request1Owner = OwnRequest(UnityWebRequest.Get(sheet1CrossPromoURL));
        UnityWebRequest request1 = request1Owner.Request;
        request1.timeout = 30;
        await request1.SendWebRequest();
        if (loaderDestroyed) return;

        Dictionary<string, List<string>> crossPromoMap = new Dictionary<string, List<string>>();

        if (request1.result == UnityWebRequest.Result.Success)
        {
            try
            {
                Logger.Note("Cross-promo mapping (Sheet 1) downloaded successfully.");
                crossPromoMap = ParseCrossPromoSheet(request1.downloadHandler.text);
            }
            catch (Exception e)
            {
                Logger.Warn("Failed to parse cross-promo mapping (Sheet 1): " + e.Message);
            }
        }
        else
        {
            Logger.Warn("Failed to download cross-promo mapping (Sheet 1). Proceeding with fallback.");
        }

        using var request2Owner = OwnRequest(UnityWebRequest.Get(sheet2GameDataURL));
        UnityWebRequest request2 = request2Owner.Request;
        request2.timeout = 30;
        await request2.SendWebRequest();
        if (loaderDestroyed) return;

        List<RemoteGameEntry> sheet2Entries = new List<RemoteGameEntry>();

        if (request2.result == UnityWebRequest.Result.Success)
        {
            try
            {
                Logger.Note("Remote game data (Sheet 2) downloaded successfully.");
                sheet2Entries = JsonConvert.DeserializeObject<List<RemoteGameEntry>>(request2.downloadHandler.text);
            }
            catch (Exception e)
            {
                Logger.Warn("Failed to parse remote game data (Sheet 2): " + e.Message);
            }
        }
        else
        {
            Logger.Warn("Failed to download remote game data (Sheet 2). Falling back to local catalog.");
            return;
        }

        Logger.Note("Filtering remote entries based on current package identifier.");

        if (sheet2Entries != null && sheet2Entries.Count > 0)
        {
            string currentPackage = Application.identifier;
            Logger.Note($"Current package identifier: {currentPackage}");

            if (crossPromoMap.TryGetValue(currentPackage, out var allowedAsins))
            {
                string targetOrientation = isPortrait ? "portrait" : "landscape";

                var filteredEntries = sheet2Entries
                    .Where(x => allowedAsins.Contains(x.asin) &&
                                x.Screenorientation != null &&
                                x.Screenorientation.ToLower() == targetOrientation)
                    .ToList();

                if (filteredEntries.Count == 0)
                {
                    Logger.Warn("No remote ads found matching the current orientation. Retaining local catalog.");
                    return;
                }

                tempRemoteCatalog.Clear();
                List<Awaitable> imageDownloadTasks = new List<Awaitable>();

                foreach (var remote in filteredEntries)
                {
                    GameAdEntry localMatch = new GameAdEntry();
                    bool hasLocalMatch = false;

                    if (localCatalog != null && localCatalog.gameEntries != null)
                    {
                        // Match by ASIN on Fire OS and by package name on the other stores.
                        bool isAmazonPlatform = AdsCallerSalon.DetectedStorePlatform ==
                                                EnumsJar_Salon.PlatformType.Amazon;

                        var match = localCatalog.gameEntries.FirstOrDefault(x =>
                            isAmazonPlatform
                                ? (!string.IsNullOrEmpty(x.asin) && x.asin == remote.asin)
                                : (!string.IsNullOrEmpty(x.gamePackageName) && x.gamePackageName == remote.packageName)
                        );

                        // Since match is a struct, validate it by checking its content fields instead of a null check
                        if (!string.IsNullOrEmpty(match.gamePackageName) || !string.IsNullOrEmpty(match.asin))
                        {
                            localMatch = match;
                            hasLocalMatch = true;
                        }
                    }

                    GameAdEntry entry = new GameAdEntry
                    {
                        gameName = remote.gameName,
                        gamePackageName = remote.packageName,
                        asin = remote.asin,
                        gameBannerImages = new List<Sprite>(),
                        gameInterstitialImages = new List<Sprite>(),
                        gameRewardedImages = new List<Sprite>(),
                        gameLargeBannerImages = new List<Sprite>(),
                        gamePopAdImages = new List<Sprite>(),
                        remoteInterstitialVideoURLs = new List<string>(),
                        remoteRewardedVideoURLs = new List<string>()
                    };

                    if (!string.IsNullOrEmpty(remote.interstitialVideos))
                    {
                        string[] iVids = remote.interstitialVideos.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var v in iVids)
                        {
                            // Convert the URL before adding it to the entry
                            string readyUrl = OutMediaUrlHelper.GetDirectDriveUrl(v.Trim());
                            entry.remoteInterstitialVideoURLs.Add(readyUrl);
                        }
                    }
                    else
                    {
                        Logger.Warn($"[CatalogLoader] Remote data missing Interstitial Video for {remote.gameName}.");
                        if (allowLocalVideoFallback && hasLocalMatch && localMatch.gameInterstitialVideos != null && localMatch.gameInterstitialVideos.Count > 0)
                        {
                            entry.gameInterstitialVideos = localMatch.gameInterstitialVideos;
                        }
                    }

                    // Rewarded Videos URL Checking
                    if (!string.IsNullOrEmpty(remote.rewardedVideos))
                    {
                        string[] rVids = remote.rewardedVideos.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var v in rVids)
                        {
                            // Convert the URL before adding it to the entry
                            string readyUrl = OutMediaUrlHelper.GetDirectDriveUrl(v.Trim());
                            entry.remoteRewardedVideoURLs.Add(readyUrl);
                        }
                    }
                    else
                    {
                        Logger.Warn($"[CatalogLoader] Remote data missing Rewarded Video for {remote.gameName}.");
                        if (allowLocalVideoFallback && hasLocalMatch && localMatch.gameRewardedVideos != null && localMatch.gameRewardedVideos.Length > 0)
                        {
                            entry.gameRewardedVideos = localMatch.gameRewardedVideos;
                        }
                    }

                    tempRemoteCatalog.Add(entry);

                    Logger.Note($"Evaluating images for game: {remote.gameName}");

                    // 1. Banner Fallback
                    if (!string.IsNullOrEmpty(remote.bannerImages))
                    {
                        imageDownloadTasks.Add(LoadImagesAsync(remote.bannerImages, entry.gameBannerImages, remote.gameName, "Banners"));
                    }
                    else if (hasLocalMatch && localMatch.gameBannerImages != null && localMatch.gameBannerImages.Count > 0)
                    {
                        Logger.Warn($"[CatalogLoader] Remote missing Banner for {remote.gameName}. Using local fallback.");
                        entry.gameBannerImages.AddRange(localMatch.gameBannerImages);
                    }

                    // 2. Interstitial Image Fallback
                    if (!string.IsNullOrEmpty(remote.interstitialImages))
                    {
                        imageDownloadTasks.Add(LoadImagesAsync(remote.interstitialImages, entry.gameInterstitialImages, remote.gameName, "Interstitials"));
                    }
                    else if (hasLocalMatch && localMatch.gameInterstitialImages != null && localMatch.gameInterstitialImages.Count > 0)
                    {
                        Logger.Warn($"[CatalogLoader] Remote missing Interstitial Image for {remote.gameName}. Using local fallback.");
                        entry.gameInterstitialImages.AddRange(localMatch.gameInterstitialImages);
                    }

                    // 3. Rewarded Image Fallback
                    if (!string.IsNullOrEmpty(remote.rewardedImages))
                    {
                        imageDownloadTasks.Add(LoadImagesAsync(remote.rewardedImages, entry.gameRewardedImages, remote.gameName, "Rewarded"));
                    }
                    else if (hasLocalMatch && localMatch.gameRewardedImages != null && localMatch.gameRewardedImages.Count > 0)
                    {
                        Logger.Warn($"[CatalogLoader] Remote missing Rewarded Image for {remote.gameName}. Using local fallback.");
                        entry.gameRewardedImages.AddRange(localMatch.gameRewardedImages);
                    }

                    // 4. Large Banner Fallback
                    if (!string.IsNullOrEmpty(remote.bigbannerImage))
                    {
                        imageDownloadTasks.Add(LoadImagesAsync(remote.bigbannerImage, entry.gameLargeBannerImages, remote.gameName, "BigBanners"));
                    }
                    else if (hasLocalMatch && localMatch.gameLargeBannerImages != null && localMatch.gameLargeBannerImages.Count > 0)
                    {
                        Logger.Warn($"[CatalogLoader] Remote missing Large Banner for {remote.gameName}. Using local fallback.");
                        entry.gameLargeBannerImages.AddRange(localMatch.gameLargeBannerImages);
                    }

                    // 5. Pop Ad Fallback
                    if (!string.IsNullOrEmpty(remote.popImages))
                    {
                        imageDownloadTasks.Add(LoadImagesAsync(remote.popImages, entry.gamePopAdImages, remote.gameName, "PopAds"));
                    }
                    else if (hasLocalMatch && localMatch.gamePopAdImages != null && localMatch.gamePopAdImages.Count > 0)
                    {
                        Logger.Warn($"[CatalogLoader] Remote missing Pop Ad for {remote.gameName}. Using local fallback.");
                        entry.gamePopAdImages.AddRange(localMatch.gamePopAdImages);
                    }
                }

                foreach (var task in imageDownloadTasks)
                {
                    await task;
                }

                if (loaderDestroyed) return;

                // Keep fallback visible during housekeeping, then publish and initialize together.
                await CleanupOrphanedMedia();
                if (loaderDestroyed) return;
                // Publish and commit success after the asynchronous boundary. If the
                // 2022 coroutine is stopped by deactivation, recovery can retry.
                runtimeCatalog = new List<GameAdEntry>(tempRemoteCatalog);
                remoteCatalogApplied = true;

                if (AdsCallerSalon.Instance != null)
                {
                    Logger.Note("Successfully applied remote catalog and re-initialized AdsCaller.");
                    AdsCallerSalon.Instance.SetRuntimeCatalog(runtimeCatalog);

                    if (AdsCallerSalon.Instance.config.canInitialize)
                        AdsCallerSalon.Instance.CheckAndInitialize();
                }

                // 2. Launch the video caching as an independent background task
                if (videoCacheMode == EnumsJar_Salon.VideoCacheMode.PreloadOnLaunch)
                {
                    // The underscore discards the awaitable, firing it off to run in the background
                    _ = PreloadVideosInBackgroundAsync(tempRemoteCatalog);
                }
            }
            else
            {
                Logger.Warn($"No cross-promo mapping found for this package: {currentPackage}. Retaining local catalog.");
            }
        }
    }

    /// <summary>
    /// Downloads videos sequentially in the background without blocking the main thread or catalog initialization.
    /// </summary>
    private async Awaitable PreloadVideosInBackgroundAsync(List<GameAdEntry> backgroundCatalog)
    {
        Logger.Note("Starting background video preloading...");

        foreach (var entry in backgroundCatalog)
        {
            if (entry.remoteInterstitialVideoURLs != null)
            {
                foreach (var url in entry.remoteInterstitialVideoURLs)
                {
                    if (loaderDestroyed) return;
                    await VideoCacher.GetOrDownloadVideoAsync(url, entry.gamePackageName, "inter");
                }
            }

            if (entry.remoteRewardedVideoURLs != null)
            {
                foreach (var url in entry.remoteRewardedVideoURLs)
                {
                    if (loaderDestroyed) return;
                    await VideoCacher.GetOrDownloadVideoAsync(url, entry.gamePackageName, "rewarded");
                }
            }
        }

        Logger.Note("Background video preloading complete.");
    }

    private Dictionary<string, List<string>> ParseCrossPromoSheet(string json)
    {
        List<Dictionary<string, string>> rawList = JsonConvert.DeserializeObject<List<Dictionary<string, string>>>(json);
        Dictionary<string, List<string>> map = new Dictionary<string, List<string>>();

        foreach (var row in rawList)
        {
            foreach (var kv in row)
            {
                string pkg = kv.Key;
                string asinsRaw = kv.Value;
                if (!string.IsNullOrEmpty(pkg) && !string.IsNullOrEmpty(asinsRaw))
                {
                    var asins = asinsRaw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(s => s.Trim())
                                        .ToList();

                    if (!map.ContainsKey(pkg))
                        map.Add(pkg, asins);
                }
            }
        }

        return map;
    }

    #endregion

    #region Image Loading & Caching

    /// <summary>
    /// Downloads images from the provided URLs. In the Editor, caches them locally for future use.
    /// Ensures files are saved with valid extensions and unique names to prevent overwriting.
    /// </summary>
    /// <summary>
    /// Downloads images from URLs if they don't exist locally. Caches them to device storage 
    /// at runtime to prevent redundant downloads on future sessions.
    /// </summary>
    // Bound every image request, including cached files. Failed images must not
    // prevent the remaining images and remote catalog from becoming usable.
    private const int ImageRequestTimeoutSeconds = 15;

    private async Awaitable LoadImagesAsync(string urls, List<Sprite> targetList, string gameName, string adForm)
    {
        if (string.IsNullOrEmpty(urls)) return;
        string[] split = urls.Split(',');
        for (int i = 0; i < split.Length; i++)
        {
            if (loaderDestroyed) return;
            string url = split[i].Trim();
            if (string.IsNullOrEmpty(url)) continue;

            string fileName = $"Image_{i}.png";
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                string extractedName = Path.GetFileName(uri.LocalPath);
                if (!string.IsNullOrEmpty(extractedName) && Path.HasExtension(extractedName))
                    fileName = $"{Path.GetFileNameWithoutExtension(extractedName)}_{i}{Path.GetExtension(extractedName)}";
            }

            string filePath;
            try
            {
                string safeGameName = string.Join("_", gameName.Split(Path.GetInvalidFileNameChars()));
                filePath = Path.Combine(Application.persistentDataPath, "AdCache", safeGameName, adForm, fileName);
            }
            catch (Exception e)
            {
                Logger.Warn($"Cannot prepare image cache for {gameName}/{adForm}: {e.Message}");
                continue;
            }

            Texture2D texture = null;
            if (File.Exists(filePath))
            {
                texture = await LoadImageTextureAsync(new Uri(filePath).AbsoluteUri);
            }
            if (texture == null)
            {
                texture = await LoadImageTextureAsync(url, filePath);
                if (texture == null) continue;
            }

            targetList.Add(Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f)));
        }
    }

    private async Awaitable<Texture2D> LoadImageTextureAsync(string url, string cachePath = null)
    {
        if (loaderDestroyed) return null;
        try
        {
            using (var requestOwner = OwnRequest(UnityWebRequestTexture.GetTexture(url)))
            {
                UnityWebRequest request = requestOwner.Request;
                request.timeout = ImageRequestTimeoutSeconds;
                await request.SendWebRequest();
                if (loaderDestroyed) return null;
                Texture2D texture = ReadImageTexture(request, url);
                if (texture != null && cachePath != null)
                {
                    byte[] data = ReadCacheData(request);
                    if (data != null && data.Length > 0)
                        await RunCacheWork(notes => WriteImageCache(data, cachePath));
                    if (loaderDestroyed)
                    {
                        Destroy(texture);
                        return null;
                    }
                }
                return texture;
            }
        }
        catch (Exception e)
        {
            // Awaiting a failed request can throw. Isolate that failure to this image.
            if (!loaderDestroyed) Logger.Warn($"Image request failed ({url}): {e.Message}");
            return null;
        }
    }

    // Copy request-owned bytes on the main thread before a worker can outlive
    // the request. Workers receive managed data only, never Unity objects.
    private static byte[] ReadCacheData(UnityWebRequest request)
    {
        try { return request.downloadHandler.data; }
        catch (Exception e)
        {
            Logger.Warn($"Failed to read image cache data: {e.Message}");
            return null;
        }
    }

    private static void WriteImageCache(byte[] data, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath));
        File.WriteAllBytes(filePath, data);
    }

    private sealed class CacheWorkResult
    {
        public readonly List<string> Notes = new List<string>();
        public string Warning;
    }

    private static CacheWorkResult ExecuteCacheWork(Action<List<string>> work, CancellationToken token)
    {
        var result = new CacheWorkResult();
        try
        {
            token.ThrowIfCancellationRequested();
            work(result.Notes);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { result.Warning = $"[CatalogLoader] Cache I/O failed: {e.Message}"; }
        return result;
    }

    private void ReportCacheWork(CacheWorkResult result)
    {
        if (loaderDestroyed) return;
        foreach (string note in result.Notes) Logger.Note(note);
        if (result.Warning != null) Logger.Warn(result.Warning);
    }

    private async Awaitable RunCacheWork(Action<List<string>> work)
    {
        CancellationToken token = cacheLifetime.Token;
#if UNITY_WEBGL && !UNITY_EDITOR
        // Browser players without managed threads retain the existing I/O path.
        await Awaitable.MainThreadAsync();
        ReportCacheWork(ExecuteCacheWork(work, token));
#else
        CacheWorkResult result;
        await Awaitable.BackgroundThreadAsync();
        try { result = ExecuteCacheWork(work, token); }
        finally { await Awaitable.MainThreadAsync(); }
        ReportCacheWork(result);
#endif
    }

    private static Texture2D ReadImageTexture(UnityWebRequest request, string url)
    {
        if (request.result != UnityWebRequest.Result.Success)
        {
            Logger.Warn($"Image request failed ({url}): {request.result}, HTTP {request.responseCode}, {request.error}");
            return null;
        }
        Texture2D texture = DownloadHandlerTexture.GetContent(request);
        if (texture == null)
            Logger.Warn($"Image request returned no decodable texture ({url}).");
        return texture;
    }

    #endregion

    #region Utility Method

    /// <summary>
    /// Scans the local device storage and deletes cached images and videos for games 
    /// that are no longer in the active remote catalog or the default local catalog.
    /// </summary>
    private async Awaitable CleanupOrphanedMedia()
    {
        Action<List<string>> work = CaptureCleanupWork();
        await RunCacheWork(work);
    }

    private Action<List<string>> CaptureCleanupWork()
    {
        // Snapshot Unity-owned state before switching threads. The worker never
        // reads a ScriptableObject, runtime catalog, Application property or logger.
        string root = Application.persistentDataPath;
        CancellationToken token = cacheLifetime.Token;
        var safeGameIds = new HashSet<string>();
        AddSafeCacheIds(tempRemoteCatalog, safeGameIds);
        if (localCatalog != null) AddSafeCacheIds(localCatalog.gameEntries, safeGameIds);
        return notes => CleanupCachedMedia(root, safeGameIds, notes, token);
    }

    private static void AddSafeCacheIds(List<GameAdEntry> catalog, HashSet<string> safeGameIds)
    {
        if (catalog == null) return;
        foreach (var entry in catalog)
        {
            if (!string.IsNullOrEmpty(entry.gameName))
                safeGameIds.Add(string.Join("_", entry.gameName.Split(Path.GetInvalidFileNameChars())));
            if (!string.IsNullOrEmpty(entry.gamePackageName))
                safeGameIds.Add(string.Join("_", entry.gamePackageName.Split(Path.GetInvalidFileNameChars())).Replace(" ", ""));
        }
    }

    private static void CleanupCachedMedia(string root, HashSet<string> safeGameIds,
        List<string> notes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string adCachePath = Path.Combine(root, "AdCache");
        if (Directory.Exists(adCachePath))
        {
            foreach (string folderPath in Directory.GetDirectories(adCachePath))
            {
                token.ThrowIfCancellationRequested();
                string folderName = new DirectoryInfo(folderPath).Name;
                if (!safeGameIds.Contains(folderName))
                {
                    // Enumerated immediate children only; keep deletion inside AdCache.
                    if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(folderPath)),
                        Path.GetFullPath(adCachePath), StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.Delete(folderPath, true);
                    notes.Add($"[Garbage Collection] Deleting orphaned image folder: {folderName}");
                }
            }
        }

        foreach (string filePath in Directory.GetFiles(root, "*.mp4"))
        {
            token.ThrowIfCancellationRequested();
            string fileName = Path.GetFileName(filePath);
            bool isSafe = false;
            foreach (string safeId in safeGameIds)
            {
                if (fileName.StartsWith(safeId + "_", StringComparison.Ordinal))
                {
                    isSafe = true;
                    break;
                }
            }
            if (!isSafe)
            {
                File.Delete(filePath);
                notes.Add($"[Garbage Collection] Deleting orphaned video: {fileName}");
            }
        }
    }
    #endregion
}

#region URL Formatting

/// <summary>
/// Utility for parsing and formatting remote media URLs for the ad system.
/// </summary>
public static class OutMediaUrlHelper
{
    /// <summary>
    /// Converts a standard Google Drive share link into a direct streamable URL.
    /// </summary>
    public static string GetDirectDriveUrl(string originalUrl)
    {
        if (string.IsNullOrWhiteSpace(originalUrl)) return originalUrl;

        string normalizedUrl = originalUrl.Trim();
        if (normalizedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedUrl = "https://" + normalizedUrl.Substring("http://".Length);
        }

        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri uri) ||
            (!string.Equals(uri.Host, "drive.google.com", StringComparison.OrdinalIgnoreCase) &&
             !uri.Host.EndsWith(".drive.google.com", StringComparison.OrdinalIgnoreCase)))
        {
            return normalizedUrl;
        }

        string fileId = null;
        string[] pathParts = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < pathParts.Length - 1; i++)
        {
            if (string.Equals(pathParts[i], "d", StringComparison.OrdinalIgnoreCase))
            {
                fileId = pathParts[i + 1];
                break;
            }
        }

        if (string.IsNullOrEmpty(fileId))
        {
            string query = uri.Query.TrimStart('?');
            foreach (string pair in query.Split('&'))
            {
                string[] keyValue = pair.Split(new[] { '=' }, 2);
                if (keyValue.Length == 2 && string.Equals(keyValue[0], "id", StringComparison.OrdinalIgnoreCase))
                {
                    fileId = Uri.UnescapeDataString(keyValue[1]);
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(fileId)
            ? normalizedUrl
            : $"https://drive.google.com/uc?export=download&id={Uri.EscapeDataString(fileId)}";
    }
}

#endregion
