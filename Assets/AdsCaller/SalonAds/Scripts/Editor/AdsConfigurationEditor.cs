using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

[CustomEditor(typeof(AdsConfiguration)), CanEditMultipleObjects]
public sealed class AdsConfigurationEditor : Editor
{
    private static readonly string[][] Sections =
    {
        new[] { "General", "canInitialize", "removeAdsPlayerPrefKey" },
        new[] { "Banner", "canShowBanner", "bannerStyle", "showBannerCloseButton", "bannerPosition", "bannerSequence", "bannerCycleSpeed", "showBannerOnStart" },
        new[] { "Large Banner (MREC)", "canShowLargeBanner", "largeBannerPosition", "largeBannerSequence" },
        new[] { "Interstitial", "canShowInterstitial", "interstitialMediaType", "interstitialSequence", "interstitialShowStoreArrowBeforeClose" },
        new[] { "Rewarded", "rewardedMediaType", "rewardedSequence", "rewardedShowStoreArrowBeforeClose", "showAdNotAvailablePopup", "adNotAvailablePopup" },
        new[] { "App Open", "canShowAppOpen", "showAppOpenOnLaunch", "showAppOpenOnResume", "AppOpenStrategy", "appOpenInitialDelaySeconds", "appOpenLaunchWindowSeconds", "minimumBackgroundSeconds", "delayBetweenAppopen", "fullscreenResumeSuppressionSeconds", "appOpenCloseButtonDelay", "appOpenSequence" },
        new[] { "Pop Ads", "canShowPopAd", "popAdSequence", "popAdCycleSpeed", "startPopAdCycleOnStart" },
        new[] { "Level Ads", "levelAdCycleSpeed", "startLevelAdCycleOnStart" },
        new[] { "Analytics", "showEventFormat", "clickEventFormat" }
    };

    public override VisualElement CreateInspectorGUI()
    {
        var root = new VisualElement();
        root.Add(new HelpBox("Cross Promo settings — expand an ad type to configure it. App Open uses existing promo images with independent rotation.", HelpBoxMessageType.Info));
        var drawn = new HashSet<string> { "m_Script" };
        foreach (var section in Sections)
        {
            var foldout = new Foldout { text = section[0], value = section[0] == "General", viewDataKey = "CrossPromo.Config." + section[0] };
            foldout.style.marginTop = 5;
            foldout.style.marginBottom = 3;
            foldout.style.paddingLeft = 4;
            foldout.style.paddingRight = 5;
            for (int i = 1; i < section.Length; i++)
            {
                var property = serializedObject.FindProperty(section[i]);
                if (property == null) continue;
                drawn.Add(property.name);
                if (property.name == "AppOpenStrategy")
                {
                    var policy = new DropdownField("Initial App Open Policy", new List<string> { "Returning users", "All users", "Resume only" }, Mathf.Clamp(property.intValue, 0, 2));
                    policy.tooltip = property.tooltip;
                    policy.showMixedValue = property.hasMultipleDifferentValues;
                    policy.RegisterValueChangedCallback(evt =>
                    {
                        serializedObject.Update();
                        property.intValue = policy.choices.IndexOf(evt.newValue);
                        serializedObject.ApplyModifiedProperties();
                    });
                    policy.TrackPropertyValue(property, p => { policy.SetValueWithoutNotify(policy.choices[Mathf.Clamp(p.intValue, 0, 2)]); policy.showMixedValue = p.hasMultipleDifferentValues; });
                    foldout.Add(policy);
                }
                else foldout.Add(new PropertyField(property));
            }
            root.Add(foldout);
        }
        // Future serialized options remain discoverable even before this inspector is updated.
        var iterator = serializedObject.GetIterator();
        if (iterator.NextVisible(true))
            do { if (!drawn.Contains(iterator.name)) root.Add(new PropertyField(iterator.Copy())); } while (iterator.NextVisible(false));
        return root;
    }
}
