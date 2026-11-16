using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

/// <summary>
/// Factory responsible for loading, instantiating, and releasing Ad UI prefabs via Addressables.
/// </summary>
public class AdUIFactory : MonoBehaviour
{
    #region Addressable Handles
    private AsyncOperationHandle<GameObject> bannerHandle;
    private AsyncOperationHandle<GameObject> largeBannerHandle;
    private AsyncOperationHandle<GameObject> interstitialHandle;
    private AsyncOperationHandle<GameObject> rewardedHandle;
    private string interstitialKey;
    private string rewardedKey;
    #endregion

    // Queue independent asset loads together; instances are still created in the
    // existing order by AdsCallerSalon. Keep every handle owned by this factory.
    internal void PreloadAdPrefabs()
    {
        if (!bannerHandle.IsValid()) bannerHandle = Addressables.LoadAssetAsync<GameObject>("SalonAds_Banner");
        LoadOrReuse(ref interstitialHandle, ref interstitialKey,
            Screen.width > Screen.height ? "SalonAds_Interstitial_landscape" : "SalonAds_Interstitial");
        LoadOrReuse(ref rewardedHandle, ref rewardedKey,
            Screen.width > Screen.height ? "SalonAds_Rewarded_landscape" : "SalonAds_Rewarded");
        if (!largeBannerHandle.IsValid()) largeBannerHandle = Addressables.LoadAssetAsync<GameObject>("SalonAds_LargeBanner");
    }

    private static void LoadOrReuse(ref AsyncOperationHandle<GameObject> handle, ref string loadedKey, string key)
    {
        if (handle.IsValid() && loadedKey == key) return;
        if (handle.IsValid()) Addressables.Release(handle);
        loadedKey = key;
        handle = Addressables.LoadAssetAsync<GameObject>(key);
    }

    #region Factory Methods

    public async Awaitable<SalonBannerAd> CreateBannerAsync(Transform parent)
    {
        if (!bannerHandle.IsValid()) bannerHandle = Addressables.LoadAssetAsync<GameObject>("SalonAds_Banner");
        GameObject prefab = await bannerHandle.Task;

        if (prefab == null) return null;

        GameObject obj = Instantiate(prefab, parent);
        obj.SetActive(false);
        return obj.GetComponent<SalonBannerAd>();
    }

    public async Awaitable<SalonInterstitialAd> CreateInterstitialAsync(Transform parent)
    {
        string key = Screen.width > Screen.height ? "SalonAds_Interstitial_landscape" : "SalonAds_Interstitial";
        LoadOrReuse(ref interstitialHandle, ref interstitialKey, key);
        GameObject prefab = await interstitialHandle.Task;

        if (prefab == null) return null;

        GameObject obj = Instantiate(prefab, parent);
        obj.SetActive(false);
        return obj.GetComponent<SalonInterstitialAd>();
    }

    public async Awaitable<OutSalonRewardedAd> CreateRewardedAsync(Transform parent)
    {
        string key = Screen.width > Screen.height ? "SalonAds_Rewarded_landscape" : "SalonAds_Rewarded";
        LoadOrReuse(ref rewardedHandle, ref rewardedKey, key);
        GameObject prefab = await rewardedHandle.Task;

        if (prefab == null) return null;

        GameObject obj = Instantiate(prefab, parent);
        obj.SetActive(false);
        return obj.GetComponent<OutSalonRewardedAd>();
    }

    public async Awaitable<SalonLargeBannerAd> CreateLargeBannerAsync(Transform parent)
    {
        if (!largeBannerHandle.IsValid()) largeBannerHandle = Addressables.LoadAssetAsync<GameObject>("SalonAds_LargeBanner");
        GameObject prefab = await largeBannerHandle.Task;

        if (prefab == null) return null;

        GameObject obj = Instantiate(prefab, parent);
        obj.SetActive(false);
        return obj.GetComponent<SalonLargeBannerAd>();
    }

    #endregion

    #region Memory Cleanup

    private void OnDestroy()
    {
        if (bannerHandle.IsValid()) Addressables.Release(bannerHandle);
        if (interstitialHandle.IsValid()) Addressables.Release(interstitialHandle);
        if (rewardedHandle.IsValid()) Addressables.Release(rewardedHandle);
        if (largeBannerHandle.IsValid()) Addressables.Release(largeBannerHandle);
    }

    #endregion
}