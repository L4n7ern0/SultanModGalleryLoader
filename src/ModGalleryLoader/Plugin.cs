using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace ModGalleryLoader;

[BepInPlugin("com.sultansgame.modgalleryloader", "ModGalleryLoader", "1.0.0")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource Logger;
    internal static ConfigEntry<bool> GroupSameCharacterPortraits;

    internal const string VanillaPrefix = "__vanilla__/";
    private static int _bypassModSpriteDepth = 0;
    internal static bool IsBypassingModSprite => _bypassModSpriteDepth > 0;
    internal static void PushBypassModSprite() => _bypassModSpriteDepth++;
    internal static void PopBypassModSprite() { if (_bypassModSpriteDepth > 0) _bypassModSpriteDepth--; }

    private static int _lastSyncedCardCount = -1;
    private static IntPtr _lastGalleryConfigPtr = IntPtr.Zero;
    private static bool _cgSynced = false;
    private static bool _modeBuilt = false;
    private static bool _appliedGroupedState = false;

    private sealed class BaseNodeSnapshot
    {
        public GalleryCardNode.ResourceNode[] Resources;
        public GalleryCardNode.PlotNode[] Plots;
    }

    private sealed class MergedGroupData
    {
        public int RepId;
        public GalleryCardNode.ResourceNode[] MergedResources;
        public GalleryCardNode.PlotNode[] MergedPlots;
    }

    private static readonly Dictionary<int, BaseNodeSnapshot> _baseSnapshots = new();
    private static readonly Dictionary<int, MergedGroupData> _mergedGroups = new();
    private static readonly HashSet<int> _hiddenSecondaryIds = new();

    internal static GalleryCardPanel ActivePanel;
    private static TMP_Text _modeBtnLabel;
    private static GameObject _modeBtnObj;
    private static Sprite _buttonFrameSprite;

    private static readonly Color ParchmentTextColor = new(0.90f, 0.85f, 0.75f, 1f);
    private static readonly Color GoldHighlightTextColor = new(0.95f, 0.84f, 0.56f, 1f);

    private static readonly HashSet<string> CharacterShowTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "other_char", "nonhuman"
    };

    private static readonly HashSet<string> PlaceholderNames = new(StringComparer.Ordinal)
    {
        "?", "\uFF1F", "??", "\uFF1F\uFF1F", "???", "\uFF1F\uFF1F\uFF1F"
    };

    private static bool IsUnityObjectAlive(UnityEngine.Object obj)
    {
        try
        {
            return obj != null && obj.Pointer != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    public override void Load()
    {
        Logger = Log;
        GroupSameCharacterPortraits = Config.Bind(
            "Display",
            "GroupSameCharacterPortraits",
            false,
            "false = 展开模式（同角色各立绘卡分别平铺展示）；true = 点进切换模式（同角色合并为一张卡，点进详情页切换全部立绘）");

        var harmony = new Harmony("com.sultansgame.modgalleryloader");
        harmony.PatchAll();
        Logger.LogInfo($"ModGalleryLoader 1.0.0 loaded. GroupSameCharacterPortraits={GroupSameCharacterPortraits.Value}");
    }

    internal static bool IsGroupedMode => GroupSameCharacterPortraits != null && GroupSameCharacterPortraits.Value;

    internal static string GetModeButtonText()
    {
        return IsGroupedMode ? "\u7ACB\u7ED8\uFF1A\u70B9\u8FDB\u5207\u6362" : "\u7ACB\u7ED8\uFF1A\u5C55\u5F00";
    }

    internal static void EnsureGallerySynced(bool force = false)
    {
        try
        {
            var dp = GameApplication.datapool;
            if (dp == null || dp.config == null) return;
            var cfg = dp.config;
            var cards = cfg.card;
            var galleryCards = cfg.gallery_cards;
            if (cards == null || galleryCards == null) return;

            int currentCardCount = cards.Count;
            bool configRebuilt = galleryCards.Pointer != _lastGalleryConfigPtr;
            if (!force && !configRebuilt && currentCardCount == _lastSyncedCardCount && _cgSynced && _modeBuilt)
            {
                if (_appliedGroupedState != IsGroupedMode)
                {
                    ApplyDisplayMode(galleryCards);
                }
                return;
            }

            // If we are re-syncing on the same config instance after grouped mode was applied, restore base snapshots first
            if (!configRebuilt && _modeBuilt && _appliedGroupedState)
            {
                RestoreBaseSnapshots(galleryCards);
            }
            if (configRebuilt)
            {
                _cgSynced = false;
                _modeBuilt = false;
                _appliedGroupedState = false;
            }

            _lastGalleryConfigPtr = galleryCards.Pointer;
            _lastSyncedCardCount = currentCardCount;

            // 1. Collect any extra <cardId>_<N>.png files from local Mod folders
            var diskAltMap = ScanModDiskAltPortraits();

            // 2. Find current max sort value
            int nextSort = 6001;
            foreach (var kv in galleryCards)
            {
                var gn = kv.Value;
                if (gn != null && gn.sort >= nextSort) nextSort = gn.sort + 1;
            }

            int addedCards = 0;
            int updatedMulti = 0;
            int addedAlts = 0;

            foreach (var kv in cards)
            {
                int cid = kv.Key;
                var card = kv.Value;
                if (card == null) continue;

                var allRes = ExtractCardResources(card);
                if (allRes.Count == 0) continue;

                // Append any disk-only <cid>_<N> portraits not already listed in card.resource
                if (diskAltMap.TryGetValue(cid, out var diskAlts))
                {
                    foreach (var dRes in diskAlts)
                    {
                        if (!allRes.Contains(dRes)) allRes.Add(dRes);
                    }
                }

                string primaryRes = allRes[0];
                int rare = card.rare > 0 ? card.rare : 2;

                if (galleryCards.ContainsKey(cid))
                {
                    var existing = galleryCards[cid];
                    if (existing == null) continue;

                    var existingList = new List<GalleryCardNode.ResourceNode>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrEmpty(primaryRes)) seen.Add(primaryRes);

                    if (existing.resources != null)
                    {
                        for (int i = 0; i < existing.resources.Length; i++)
                        {
                            var rn = existing.resources[i];
                            if (rn == null || string.IsNullOrEmpty(rn.pic_res)) continue;
                            if (seen.Add(rn.pic_res)) existingList.Add(rn);
                        }
                    }

                    int addedHere = 0;
                    for (int i = 1; i < allRes.Count; i++)
                    {
                        string pic = allRes[i];
                        if (string.IsNullOrEmpty(pic)) continue;
                        if (seen.Add(pic))
                        {
                            var rn = new GalleryCardNode.ResourceNode();
                            rn.pic_res = pic;
                            rn.rare = rare;
                            existingList.Add(rn);
                            addedHere++;
                            addedAlts++;
                        }
                    }

                    if (addedHere > 0)
                    {
                        existing.resources = ToIl2CppResourceArray(existingList);
                        updatedMulti++;
                    }
                }
                else
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrEmpty(primaryRes)) seen.Add(primaryRes);

                    var extraList = new List<GalleryCardNode.ResourceNode>();
                    for (int i = 1; i < allRes.Count; i++)
                    {
                        string pic = allRes[i];
                        if (string.IsNullOrEmpty(pic)) continue;
                        if (seen.Add(pic))
                        {
                            var rn = new GalleryCardNode.ResourceNode();
                            rn.pic_res = pic;
                            rn.rare = rare;
                            extraList.Add(rn);
                            addedAlts++;
                        }
                    }

                    var node = new GalleryCardNode();
                    node.id = cid;
                    node.is_show = 0;
                    node.show_type = InferShowType(card);
                    node.sort = nextSort++;
                    node.resources = ToIl2CppResourceArray(extraList);
                    node.plots = new Il2CppReferenceArray<GalleryCardNode.PlotNode>(0);

                    galleryCards[cid] = node;
                    addedCards++;
                }
            }

            // 3. Preserve vanilla original portraits in the gallery for any Mod-overridden cards (e.g., gender-bend mods)
            int addedVanillaCompare = InjectVanillaComparePortraits(dp, cards, galleryCards);

            // 4. Sync custom ending CGs (over_cg_6001..6003) into config.gallery_cg
            int addedCg = 0;
            if (!_cgSynced && cfg.gallery_cg != null)
            {
                addedCg = SyncCustomCGs(cfg.gallery_cg);
                _cgSynced = true;
            }

            // 5. Snapshot expanded baseline and build same-character merge table
            BuildSnapshotsAndGroups(cards, galleryCards);
            _modeBuilt = true;
            ApplyDisplayMode(galleryCards);

            Logger?.LogInfo(
                $"[ModGalleryLoader] Synced gallery: addedCards={addedCards}, updatedMultiCards={updatedMulti}, " +
                $"addedAltPortraits={addedAlts}, addedVanillaCompare={addedVanillaCompare}, addedCGs={addedCg}, " +
                $"mergedCharGroups={_mergedGroups.Count}, collapsedCards={_hiddenSecondaryIds.Count}, " +
                $"mode={(IsGroupedMode ? "Grouped" : "Expanded")} (totalGalleryCards={galleryCards.Count})");
        }
        catch (Exception ex)
        {
            Logger?.LogError($"[ModGalleryLoader] EnsureGallerySynced failed: {ex}");
        }
    }

    private static bool HasVanillaBuiltinSprite(Datapool dp, string resPath, Dictionary<string, bool> cache)
    {
        if (string.IsNullOrEmpty(resPath)) return false;
        if (cache.TryGetValue(resPath, out bool cached)) return cached;

        bool exists = false;
        PushBypassModSprite();
        try
        {
            var sp = dp.LoadSprite(resPath);
            exists = IsUnityObjectAlive(sp);
        }
        catch
        {
            exists = false;
        }
        finally
        {
            PopBypassModSprite();
        }

        cache[resPath] = exists;
        return exists;
    }

    private static int InjectVanillaComparePortraits(Datapool dp, IntKeyConfig<CardNode> cards, IntKeyConfig<GalleryCardNode> galleryCards)
    {
        int addedVanilla = 0;
        var vanillaExistsCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in galleryCards)
        {
            int cid = kv.Key;
            var gNode = kv.Value;
            if (gNode == null) continue;
            if (!cards.ContainsKey(cid)) continue;

            var card = cards[cid];
            if (card == null) continue;
            int rare = card.rare > 0 ? card.rare : 2;

            var cardRes = ExtractCardResources(card);
            string primaryRes = cardRes.Count > 0 ? cardRes[0] : "";

            var resList = new List<GalleryCardNode.ResourceNode>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(string pic, int rare)>();

            if (!string.IsNullOrEmpty(primaryRes))
            {
                seen.Add(primaryRes);
                if (!primaryRes.StartsWith(VanillaPrefix, StringComparison.Ordinal))
                {
                    candidates.Add((primaryRes, rare));
                }
            }

            if (gNode.resources != null)
            {
                for (int i = 0; i < gNode.resources.Length; i++)
                {
                    var rn = gNode.resources[i];
                    if (rn == null || string.IsNullOrEmpty(rn.pic_res)) continue;
                    if (seen.Add(rn.pic_res))
                    {
                        resList.Add(rn);
                        if (!rn.pic_res.StartsWith(VanillaPrefix, StringComparison.Ordinal))
                        {
                            candidates.Add((rn.pic_res, rn.rare > 0 ? rn.rare : rare));
                        }
                    }
                }
            }

            int addedHere = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                string pic = candidates[i].pic;
                int r = candidates[i].rare;
                bool overriddenByMod = false;
                try { overriddenByMod = dp.HasModSprite(pic); } catch { }
                if (!overriddenByMod) continue;

                if (!HasVanillaBuiltinSprite(dp, pic, vanillaExistsCache)) continue;

                string vanillaRes = VanillaPrefix + pic;
                if (seen.Add(vanillaRes))
                {
                    var vrn = new GalleryCardNode.ResourceNode();
                    vrn.pic_res = vanillaRes;
                    vrn.rare = r;
                    resList.Add(vrn);
                    addedHere++;
                    addedVanilla++;
                }
            }

            if (addedHere > 0)
            {
                gNode.resources = ToIl2CppResourceArray(resList);
            }
        }

        return addedVanilla;
    }

    private static void BuildSnapshotsAndGroups(IntKeyConfig<CardNode> cards, IntKeyConfig<GalleryCardNode> galleryCards)
    {
        _baseSnapshots.Clear();
        _mergedGroups.Clear();
        _hiddenSecondaryIds.Clear();

        var groupsByKey = new Dictionary<string, List<(int id, int sort, GalleryCardNode node, CardNode card)>>(StringComparer.Ordinal);

        foreach (var kv in galleryCards)
        {
            int cid = kv.Key;
            var gNode = kv.Value;
            if (gNode == null) continue;

            // Capture unmerged baseline snapshot
            var baseRes = CopyResourceArray(gNode.resources);
            var basePlots = CopyPlotArray(gNode.plots);
            _baseSnapshots[cid] = new BaseNodeSnapshot
            {
                Resources = baseRes,
                Plots = basePlots
            };

            string showType = gNode.show_type ?? "";
            if (!CharacterShowTypes.Contains(showType)) continue;
            if (!cards.ContainsKey(cid)) continue;

            var card = cards[cid];
            if (card == null) continue;

            string name = (card.name ?? "").Trim();
            if (string.IsNullOrEmpty(name) || PlaceholderNames.Contains(name)) continue;

            string key = showType + "\u001F" + name;
            if (!groupsByKey.TryGetValue(key, out var list))
            {
                list = new List<(int, int, GalleryCardNode, CardNode)>();
                groupsByKey[key] = list;
            }
            list.Add((cid, gNode.sort, gNode, card));
        }

        foreach (var kv in groupsByKey)
        {
            var members = kv.Value;
            if (members.Count < 2) continue;

            members.Sort((a, b) =>
            {
                int cmp = a.sort.CompareTo(b.sort);
                return cmp != 0 ? cmp : a.id.CompareTo(b.id);
            });

            var rep = members[0];
            var repResList = ExtractCardResources(rep.card);
            string repPrimary = repResList.Count > 0 ? repResList[0] : "";

            var seenPics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(repPrimary)) seenPics.Add(repPrimary);

            var mergedRes = new List<GalleryCardNode.ResourceNode>();
            var mergedPlots = new List<GalleryCardNode.PlotNode>();
            var seenPlots = new HashSet<string>(StringComparer.Ordinal);

            // Representative's own base resources & plots
            if (_baseSnapshots.TryGetValue(rep.id, out var repSnap))
            {
                foreach (var rn in repSnap.Resources)
                {
                    if (rn != null && !string.IsNullOrEmpty(rn.pic_res) && seenPics.Add(rn.pic_res))
                    {
                        mergedRes.Add(rn);
                    }
                }
                AddUniquePlots(repSnap.Plots, mergedPlots, seenPlots);
            }

            // Secondary cards' primary portraits + alt resources + plots
            for (int m = 1; m < members.Count; m++)
            {
                var sec = members[m];
                _hiddenSecondaryIds.Add(sec.id);

                int secRare = sec.card.rare > 0 ? sec.card.rare : 2;
                var secCardRes = ExtractCardResources(sec.card);
                for (int i = 0; i < secCardRes.Count; i++)
                {
                    string pic = secCardRes[i];
                    if (!string.IsNullOrEmpty(pic) && seenPics.Add(pic))
                    {
                        var rn = new GalleryCardNode.ResourceNode();
                        rn.pic_res = pic;
                        rn.rare = secRare;
                        mergedRes.Add(rn);
                    }
                }

                if (_baseSnapshots.TryGetValue(sec.id, out var secSnap))
                {
                    foreach (var rn in secSnap.Resources)
                    {
                        if (rn != null && !string.IsNullOrEmpty(rn.pic_res) && seenPics.Add(rn.pic_res))
                        {
                            mergedRes.Add(rn);
                        }
                    }
                    AddUniquePlots(secSnap.Plots, mergedPlots, seenPlots);
                }
            }

            _mergedGroups[rep.id] = new MergedGroupData
            {
                RepId = rep.id,
                MergedResources = mergedRes.ToArray(),
                MergedPlots = mergedPlots.ToArray()
            };
        }
    }

    private static void AddUniquePlots(
        GalleryCardNode.PlotNode[] source,
        List<GalleryCardNode.PlotNode> target,
        HashSet<string> seen)
    {
        if (source == null) return;
        for (int i = 0; i < source.Length; i++)
        {
            var p = source[i];
            if (p == null) continue;
            string pKey = !string.IsNullOrEmpty(p.guid) ? p.guid : (p.title ?? "");
            if (string.IsNullOrEmpty(pKey) || seen.Add(pKey))
            {
                target.Add(p);
            }
        }
    }

    private static void RestoreBaseSnapshots(IntKeyConfig<GalleryCardNode> galleryCards)
    {
        foreach (var kv in _mergedGroups)
        {
            int repId = kv.Key;
            if (!galleryCards.ContainsKey(repId)) continue;
            var gNode = galleryCards[repId];
            if (gNode == null) continue;
            if (!_baseSnapshots.TryGetValue(repId, out var snap)) continue;

            gNode.resources = ToIl2CppResourceArray(snap.Resources);
            gNode.plots = ToIl2CppPlotArray(snap.Plots);
        }
        _appliedGroupedState = false;
    }

    internal static void ApplyDisplayMode(IntKeyConfig<GalleryCardNode> galleryCards = null)
    {
        if (galleryCards == null)
        {
            galleryCards = GameApplication.datapool?.config?.gallery_cards;
        }
        if (galleryCards == null || !_modeBuilt) return;

        bool grouped = IsGroupedMode;
        if (grouped)
        {
            foreach (var kv in _mergedGroups)
            {
                int repId = kv.Key;
                if (!galleryCards.ContainsKey(repId)) continue;
                var gNode = galleryCards[repId];
                if (gNode == null) continue;

                gNode.resources = ToIl2CppResourceArray(kv.Value.MergedResources);
                gNode.plots = ToIl2CppPlotArray(kv.Value.MergedPlots);
            }
            _appliedGroupedState = true;
        }
        else
        {
            RestoreBaseSnapshots(galleryCards);
        }
    }

    internal static bool IsHiddenInCurrentMode(int cardId)
    {
        return IsGroupedMode && _hiddenSecondaryIds.Contains(cardId);
    }

    internal static void ToggleDisplayMode()
    {
        try
        {
            GroupSameCharacterPortraits.Value = !GroupSameCharacterPortraits.Value;
            ApplyDisplayMode();
            UpdateModeButtonLabel();
            RefreshActivePanel();
            Logger?.LogInfo($"[ModGalleryLoader] Switched portrait display mode to: {(IsGroupedMode ? "Grouped (点进切换)" : "Expanded (展开)")}");
        }
        catch (Exception ex)
        {
            Logger?.LogError($"[ModGalleryLoader] ToggleDisplayMode failed: {ex}");
        }
    }

    internal static void OnPanelClosed(GalleryCardPanel panel)
    {
        if (panel == null || ReferenceEquals(panel, ActivePanel) || !IsUnityObjectAlive(ActivePanel))
        {
            ActivePanel = null;
            _modeBtnObj = null;
            _modeBtnLabel = null;
        }
    }

    private static void RefreshActivePanel()
    {
        var panel = ActivePanel;
        if (!IsUnityObjectAlive(panel) || !IsUnityObjectAlive(panel.gameObject) || !panel.gameObject.activeInHierarchy) return;

        try
        {
            if (IsUnityObjectAlive(panel.Input) && !string.IsNullOrWhiteSpace(panel.Input.text))
            {
                panel.SearchCard();
            }
            else if (!string.IsNullOrEmpty(panel.current_type))
            {
                panel.ChangeType(true, panel.current_type);
            }
            else
            {
                panel.GetCards();
            }
        }
        catch (Exception ex)
        {
            Logger?.LogWarning($"[ModGalleryLoader] RefreshActivePanel failed: {ex}");
        }
    }

    internal static void UpdateModeButtonLabel()
    {
        if (IsUnityObjectAlive(_modeBtnLabel))
        {
            _modeBtnLabel.text = GetModeButtonText();
            _modeBtnLabel.color = IsGroupedMode ? GoldHighlightTextColor : ParchmentTextColor;
        }
    }

    internal static void EnsureModeToggleButton(GalleryCardPanel panel)
    {
        if (!IsUnityObjectAlive(panel)) return;
        ActivePanel = panel;

        try
        {
            if (IsUnityObjectAlive(_modeBtnObj) && IsUnityObjectAlive(_modeBtnLabel))
            {
                var btnTf = _modeBtnObj.transform;
                if (IsUnityObjectAlive(btnTf) && btnTf.IsChildOf(panel.transform))
                {
                    var existingImg = _modeBtnObj.GetComponent<Image>();
                    if (IsUnityObjectAlive(existingImg) && (!IsUnityObjectAlive(existingImg.sprite) || !IsUnityObjectAlive(existingImg.sprite.texture)))
                    {
                        existingImg.sprite = GetOrCreateButtonFrameSprite();
                    }
                    UpdateModeButtonLabel();
                    return;
                }
            }

            _modeBtnObj = null;
            _modeBtnLabel = null;

            // Anchor cleanly beside SearchInput / SearchBtn without affecting vanilla layout groups
            RectTransform anchorRef = null;
            if (IsUnityObjectAlive(panel.Input)) anchorRef = panel.Input.GetComponent<RectTransform>();
            if (!IsUnityObjectAlive(anchorRef) && IsUnityObjectAlive(panel.SearchInput)) anchorRef = panel.SearchInput.GetComponent<RectTransform>();
            if (!IsUnityObjectAlive(anchorRef) && IsUnityObjectAlive(panel.SearchBtn)) anchorRef = panel.SearchBtn.GetComponent<RectTransform>();

            Transform parentTf = (IsUnityObjectAlive(anchorRef) && IsUnityObjectAlive(anchorRef.parent))
                ? anchorRef.parent
                : panel.transform;

            if (!IsUnityObjectAlive(parentTf)) return;

            // Reuse existing button if panel was only hidden and reopened
            var foundTf = parentTf.Find("ModGalleryModeToggleBtn");
            if (IsUnityObjectAlive(foundTf))
            {
                _modeBtnObj = foundTf.gameObject;
                _modeBtnLabel = _modeBtnObj.GetComponentInChildren<TMP_Text>(true);
                var existingImg = _modeBtnObj.GetComponent<Image>();
                if (IsUnityObjectAlive(existingImg) && (!IsUnityObjectAlive(existingImg.sprite) || !IsUnityObjectAlive(existingImg.sprite.texture)))
                {
                    existingImg.sprite = GetOrCreateButtonFrameSprite();
                }
                UpdateModeButtonLabel();
                return;
            }

            // Borrow TMP font from an existing label in GalleryCardPanel
            TMP_FontAsset fontAsset = null;
            var existingTmps = panel.GetComponentsInChildren<TMP_Text>(true);
            if (existingTmps != null)
            {
                for (int i = 0; i < existingTmps.Length; i++)
                {
                    if (IsUnityObjectAlive(existingTmps[i]) && IsUnityObjectAlive(existingTmps[i].font))
                    {
                        fontAsset = existingTmps[i].font;
                        break;
                    }
                }
            }

            var btnGo = new GameObject("ModGalleryModeToggleBtn");
            var rt = btnGo.GetComponent<RectTransform>() ?? btnGo.AddComponent<RectTransform>();
            btnGo.transform.SetParent(parentTf, false);

            var le = btnGo.AddComponent<LayoutElement>();
            le.ignoreLayout = true;

            float refH = (IsUnityObjectAlive(anchorRef) && anchorRef.rect.height > 10f) ? anchorRef.rect.height : 0f;
            const float btnW = 264f;
            float btnH = Mathf.Clamp(Mathf.Max(58f, refH), 58f, 76f);

            if (IsUnityObjectAlive(anchorRef))
            {
                rt.anchorMin = anchorRef.anchorMin;
                rt.anchorMax = anchorRef.anchorMax;
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(btnW, btnH);

                // Place to the left of the search input with a clean 18px gap
                float refHalfW = anchorRef.rect.width > 10f ? anchorRef.rect.width * 0.5f : 120f;
                float refCenterX = anchorRef.anchoredPosition.x + (0.5f - anchorRef.pivot.x) * (refHalfW * 2f);
                float refCenterY = anchorRef.anchoredPosition.y + (0.5f - anchorRef.pivot.y) * (refH > 10f ? refH : btnH);

                // If SearchInput sits near the left half, place to the right; otherwise place to the left
                float posX = refCenterX >= 0f
                    ? (refCenterX - refHalfW - 18f - btnW * 0.5f)
                    : (refCenterX + refHalfW + 18f + btnW * 0.5f);

                rt.anchoredPosition = new Vector2(posX, refCenterY);
            }
            else
            {
                rt.anchorMin = new Vector2(1f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(btnW, btnH);
                rt.anchoredPosition = new Vector2(-140f, -48f);
            }

            var bgImg = btnGo.AddComponent<Image>();
            bgImg.sprite = GetOrCreateButtonFrameSprite();
            bgImg.type = Image.Type.Sliced;
            bgImg.color = Color.white;
            bgImg.raycastTarget = true;

            var btn = btnGo.AddComponent<Button>();
            btn.targetGraphic = bgImg;
            var cb = btn.colors;
            cb.normalColor = new Color(1f, 1f, 1f, 0.96f);
            cb.highlightedColor = new Color(1.12f, 1.08f, 0.98f, 1f);
            cb.pressedColor = new Color(0.86f, 0.80f, 0.72f, 1f);
            cb.selectedColor = cb.normalColor;
            btn.colors = cb;
            btn.onClick.AddListener((UnityAction)(() => ToggleDisplayMode()));

            var labelGo = new GameObject("Label");
            var labelRt = labelGo.GetComponent<RectTransform>() ?? labelGo.AddComponent<RectTransform>();
            labelGo.transform.SetParent(btnGo.transform, false);
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = new Vector2(18f, 4f);
            labelRt.offsetMax = new Vector2(-18f, -4f);

            var tmp = labelGo.AddComponent<TextMeshProUGUI>();
            if (IsUnityObjectAlive(fontAsset)) tmp.font = fontAsset;
            tmp.text = GetModeButtonText();
            tmp.fontSize = 30f;
            tmp.enableAutoSizing = true;
            tmp.fontSizeMin = 22f;
            tmp.fontSizeMax = 32f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = IsGroupedMode ? GoldHighlightTextColor : ParchmentTextColor;
            tmp.raycastTarget = false;

            btnGo.transform.SetAsLastSibling();

            _modeBtnObj = btnGo;
            _modeBtnLabel = tmp;
        }
        catch (Exception ex)
        {
            Logger?.LogWarning($"[ModGalleryLoader] EnsureModeToggleButton failed: {ex}");
        }
    }

    #region Procedural Sultan's Game Gilded Frame Sprite

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
        return t * t * (3f - 2f * t);
    }

    private static float ChamferRectSdf(float px, float py, float halfW, float halfH, float chamfer)
    {
        float ax = Mathf.Abs(px) - halfW;
        float ay = Mathf.Abs(py) - halfH;
        float boxD = Mathf.Max(ax, ay);
        float diagD = ((Mathf.Abs(px) - (halfW - chamfer)) + (Mathf.Abs(py) - (halfH - chamfer))) * 0.70710678f;
        return Mathf.Max(boxD, diagD);
    }

    private static Color BlendOver(Color dst, Color src)
    {
        float outA = src.a + dst.a * (1f - src.a);
        if (outA <= 0.0001f) return new Color(0f, 0f, 0f, 0f);
        float r = (src.r * src.a + dst.r * dst.a * (1f - src.a)) / outA;
        float g = (src.g * src.a + dst.g * dst.a * (1f - src.a)) / outA;
        float b = (src.b * src.a + dst.b * dst.a * (1f - src.a)) / outA;
        return new Color(r, g, b, outA);
    }

    private static Sprite GetOrCreateButtonFrameSprite()
    {
        if (IsUnityObjectAlive(_buttonFrameSprite) && IsUnityObjectAlive(_buttonFrameSprite.texture))
        {
            return _buttonFrameSprite;
        }

        const int size = 96;
        const float half = (size - 1) * 0.5f;
        const float margin = 4.0f;
        const float halfBox = half - margin;
        const float chamfer = 8.5f;

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        tex.filterMode = FilterMode.Bilinear;
        tex.wrapMode = TextureWrapMode.Clamp;

        Color fillTop = new(0.135f, 0.098f, 0.068f, 0.90f);
        Color fillBot = new(0.082f, 0.058f, 0.040f, 0.93f);
        Color goldTop = new(0.76f, 0.64f, 0.40f, 0.96f);
        Color goldBot = new(0.49f, 0.39f, 0.23f, 0.94f);
        Color grooveCol = new(0.09f, 0.065f, 0.042f, 0.96f);
        Color innerHairline = new(0.58f, 0.47f, 0.28f, 0.52f);
        Color cornerStudCol = new(0.82f, 0.70f, 0.45f, 0.88f);

        for (int y = 0; y < size; y++)
        {
            float v = y / (float)(size - 1);
            float py = y - half;
            Color fillBase = Color.Lerp(fillBot, fillTop, v);
            Color rimBase = Color.Lerp(goldBot, goldTop, v);

            for (int x = 0; x < size; x++)
            {
                float px = x - half;
                float d = ChamferRectSdf(px, py, halfBox, halfBox, chamfer);
                Color col = new(0f, 0f, 0f, 0f);

                if (d > -0.5f && d < 4.0f)
                {
                    float shadowA = (1f - SmoothStep(0f, 3.8f, d)) * 0.58f;
                    col = new Color(0.03f, 0.02f, 0.01f, shadowA);
                }

                if (d < 0.8f)
                {
                    float insideMask = 1f - SmoothStep(-0.7f, 0.6f, d);
                    float edgeDarken = SmoothStep(-14f, -4.5f, d) * 0.20f;
                    Color inner = new(
                        fillBase.r * (1f - edgeDarken),
                        fillBase.g * (1f - edgeDarken),
                        fillBase.b * (1f - edgeDarken),
                        fillBase.a);

                    float innerLine = 1f - SmoothStep(0.0f, 0.85f, Mathf.Abs(d + 4.9f));
                    if (innerLine > 0.001f)
                    {
                        inner = BlendOver(inner, new Color(innerHairline.r, innerHairline.g, innerHairline.b, innerHairline.a * innerLine));
                    }

                    float grooveMask = SmoothStep(-4.3f, -3.5f, d) * (1f - SmoothStep(-2.5f, -1.8f, d));
                    if (grooveMask > 0.001f)
                    {
                        inner = Color.Lerp(inner, grooveCol, grooveMask * 0.85f);
                    }

                    float rimMask = SmoothStep(-2.4f, -1.6f, d);
                    if (rimMask > 0.001f)
                    {
                        float topGlint = (py > 0f) ? SmoothStep(-1.4f, -0.3f, d) * 0.16f : 0f;
                        Color rim = new(
                            Mathf.Clamp01(rimBase.r + topGlint),
                            Mathf.Clamp01(rimBase.g + topGlint * 0.9f),
                            Mathf.Clamp01(rimBase.b + topGlint * 0.6f),
                            rimBase.a);
                        inner = Color.Lerp(inner, rim, rimMask);
                    }

                    float studOffset = halfBox - chamfer - 2.6f;
                    float sdx = Mathf.Abs(Mathf.Abs(px) - studOffset);
                    float sdy = Mathf.Abs(Mathf.Abs(py) - studOffset);
                    float studD = (sdx + sdy) - 2.2f;
                    if (studD < 0.8f && d < -3.2f)
                    {
                        float studA = (1f - SmoothStep(-0.6f, 0.7f, studD)) * cornerStudCol.a;
                        inner = BlendOver(inner, new Color(cornerStudCol.r, cornerStudCol.g, cornerStudCol.b, studA));
                    }

                    inner.a *= insideMask;
                    col = BlendOver(col, inner);
                }

                tex.SetPixel(x, y, col);
            }
        }

        tex.Apply();
        _buttonFrameSprite = Sprite.Create(
            tex,
            new Rect(0f, 0f, size, size),
            new Vector2(0.5f, 0.5f),
            100f,
            0u,
            SpriteMeshType.FullRect,
            new Vector4(24f, 24f, 24f, 24f));
        _buttonFrameSprite.hideFlags = HideFlags.HideAndDontSave;
        return _buttonFrameSprite;
    }

    #endregion

    private static GalleryCardNode.ResourceNode[] CopyResourceArray(Il2CppReferenceArray<GalleryCardNode.ResourceNode> src)
    {
        if (src == null || src.Length == 0) return Array.Empty<GalleryCardNode.ResourceNode>();
        var arr = new GalleryCardNode.ResourceNode[src.Length];
        for (int i = 0; i < src.Length; i++) arr[i] = src[i];
        return arr;
    }

    private static GalleryCardNode.PlotNode[] CopyPlotArray(Il2CppReferenceArray<GalleryCardNode.PlotNode> src)
    {
        if (src == null || src.Length == 0) return Array.Empty<GalleryCardNode.PlotNode>();
        var arr = new GalleryCardNode.PlotNode[src.Length];
        for (int i = 0; i < src.Length; i++) arr[i] = src[i];
        return arr;
    }

    private static Il2CppReferenceArray<GalleryCardNode.ResourceNode> ToIl2CppResourceArray(IList<GalleryCardNode.ResourceNode> list)
    {
        int count = list?.Count ?? 0;
        var arr = new Il2CppReferenceArray<GalleryCardNode.ResourceNode>(count);
        for (int i = 0; i < count; i++) arr[i] = list[i];
        return arr;
    }

    private static Il2CppReferenceArray<GalleryCardNode.PlotNode> ToIl2CppPlotArray(IList<GalleryCardNode.PlotNode> list)
    {
        int count = list?.Count ?? 0;
        var arr = new Il2CppReferenceArray<GalleryCardNode.PlotNode>(count);
        for (int i = 0; i < count; i++) arr[i] = list[i];
        return arr;
    }

    private static List<string> ExtractCardResources(CardNode card)
    {
        var list = new List<string>();
        try
        {
            var r = card.resource;
            if (r == null) return list;
            if (r.Values != null && r.Values.Count > 0)
            {
                for (int i = 0; i < r.Values.Count; i++)
                {
                    string v = r.Values[i];
                    if (!string.IsNullOrWhiteSpace(v) && !list.Contains(v)) list.Add(v.Trim());
                }
            }
            else if (!string.IsNullOrWhiteSpace(r.Value))
            {
                list.Add(r.Value.Trim());
            }
        }
        catch { }
        return list;
    }

    private static List<string> EnumerateModSubDirs(string sub1, string sub2)
    {
        var dirs = new List<string>();
        try
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string modRoot = Path.Combine(docs, "DoubleCross", "SultansGame", "Mod");
            if (Directory.Exists(modRoot))
            {
                foreach (var modDir in Directory.GetDirectories(modRoot))
                {
                    string target = Path.Combine(modDir, sub1, sub2);
                    if (Directory.Exists(target)) dirs.Add(target);
                }
            }

            var steamAppsDir = new DirectoryInfo(Paths.GameRootPath).Parent?.Parent;
            if (steamAppsDir != null)
            {
                string workshopRoot = Path.Combine(steamAppsDir.FullName, "workshop", "content", "3117820");
                if (Directory.Exists(workshopRoot))
                {
                    foreach (var modDir in Directory.GetDirectories(workshopRoot))
                    {
                        string target = Path.Combine(modDir, sub1, sub2);
                        if (Directory.Exists(target)) dirs.Add(target);
                    }
                }
            }
        }
        catch { }
        return dirs;
    }

    private static Dictionary<int, List<string>> ScanModDiskAltPortraits()
    {
        var map = new Dictionary<int, List<string>>();
        try
        {
            var candidates = EnumerateModSubDirs("image", "cards");
            var rx = new Regex(@"^(\d+)_(\d+)$", RegexOptions.Compiled);
            foreach (var dir in candidates)
            {
                foreach (var file in Directory.GetFiles(dir, "*.png"))
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    var m = rx.Match(stem);
                    if (!m.Success) continue;
                    if (!int.TryParse(m.Groups[1].Value, out int baseId)) continue;
                    string resPath = "cards/" + stem;
                    if (!map.TryGetValue(baseId, out var list))
                    {
                        list = new List<string>();
                        map[baseId] = list;
                    }
                    if (!list.Contains(resPath)) list.Add(resPath);
                }
            }

            foreach (var kv in map) kv.Value.Sort(StringComparer.Ordinal);
        }
        catch { }
        return map;
    }

    private static int SyncCustomCGs(IntKeyConfig<GalleryCGNode> galleryCg)
    {
        int added = 0;
        var specs = new (int id, int overId, string res, string title)[]
        {
            (16, 6001, "over_cg/over_cg_6001", "\u5B64\u72EC\u7684\u6C99\u6F20"),
            (17, 6002, "over_cg/over_cg_6002", "\u6C38\u6052\u7684\u72E9\u730E"),
            (18, 6003, "over_cg/over_cg_6003", "\u65E0\u5C3D\u7684\u65F6\u95F4")
        };

        var cgDirs = EnumerateModSubDirs("image", "over_cg");
        if (cgDirs.Count == 0) return 0;

        foreach (var s in specs)
        {
            if (galleryCg.ContainsKey(s.id)) continue;
            string pngName = Path.GetFileName(s.res) + ".png";
            bool found = false;
            for (int i = 0; i < cgDirs.Count; i++)
            {
                if (File.Exists(Path.Combine(cgDirs[i], pngName)))
                {
                    found = true;
                    break;
                }
            }
            if (!found) continue;

            var node = new GalleryCGNode();
            node.id = s.id;
            var overs = new Il2CppStructArray<int>(1);
            overs[0] = s.overId;
            node.over_id = overs;
            node.icon = "over_cg_icon/cg_15";
            node.icon_deselect = "over_cg_icon/cg_15_deselect";
            node.icon_lock = "over_cg_icon/cg_15_lock";
            node.big_resource = s.res;
            node.title = s.title;

            galleryCg[s.id] = node;
            added++;
        }
        return added;
    }

    private static string InferShowType(CardNode card)
    {
        string type = card.type ?? "";
        string title = card.title ?? "";
        bool HasTag(string tag)
        {
            try { return card._tag_k__BackingField != null && card._tag_k__BackingField.ContainsKey(tag); }
            catch { return false; }
        }

        if (HasTag("\u602A\u7269") || HasTag("\u90AA\u7269") || title == "\u90AA\u7269") return "nonhuman";
        if (HasTag("\u91CE\u517D") || HasTag("\u52A8\u7269") || HasTag("\u5750\u9A91")) return "animal";
        if (HasTag("\u90E8\u961F")) return "army";
        if (type == "char") return (card._is_only_k__BackingField || card.rare >= 2) ? "char" : "other_char";
        if (HasTag("\u6B66\u5668") || HasTag("\u670D\u88C5") || HasTag("\u9970\u54C1") || HasTag("\u88C5\u5907")) return "weapon_equip";
        if (HasTag("\u5947\u73CD")) return "treasure";
        if (HasTag("\u6D88\u8017\u54C1")) return "consumables";
        if (HasTag("\u98DF\u7269")) return "food";
        if (HasTag("\u4E66") || HasTag("\u9605\u8BFB")) return "book";
        if (HasTag("\u601D\u6F6E") || HasTag("\u4FE1\u5FF5")) return "symbolism";
        return "others";
    }
}

[HarmonyPatch(typeof(GalleryCardPanel), nameof(GalleryCardPanel.Awake))]
internal static class GalleryCardPanelAwakePatch
{
    private static void Postfix(GalleryCardPanel __instance)
    {
        Plugin.EnsureGallerySynced();
        Plugin.EnsureModeToggleButton(__instance);
    }
}

[HarmonyPatch(typeof(GalleryCardPanel), nameof(GalleryCardPanel.GetCards))]
internal static class GalleryCardPanelGetCardsPatch
{
    private static void Prefix(GalleryCardPanel __instance)
    {
        Plugin.EnsureGallerySynced();
        Plugin.EnsureModeToggleButton(__instance);
    }
}

[HarmonyPatch(typeof(GalleryCardPanel), nameof(GalleryCardPanel.ShowCards))]
internal static class GalleryCardPanelShowCardsPatch
{
    private static void Prefix(GalleryCardPanel __instance, ref Il2CppSystem.Collections.Generic.List<GalleryCardNode> show_cards)
    {
        Plugin.EnsureGallerySynced();
        Plugin.EnsureModeToggleButton(__instance);

        if (!Plugin.IsGroupedMode || show_cards == null || show_cards.Count == 0) return;

        var filtered = new Il2CppSystem.Collections.Generic.List<GalleryCardNode>(show_cards.Count);
        for (int i = 0; i < show_cards.Count; i++)
        {
            var node = show_cards[i];
            if (node == null) continue;
            if (Plugin.IsHiddenInCurrentMode(node.id)) continue;
            filtered.Add(node);
        }
        show_cards = filtered;
    }
}

[HarmonyPatch(typeof(GalleryCardPanel), nameof(GalleryCardPanel.OnClose))]
internal static class GalleryCardPanelOnClosePatch
{
    private static void Postfix(GalleryCardPanel __instance)
    {
        Plugin.OnPanelClosed(__instance);
    }
}

[HarmonyPatch(typeof(GalleryCardInfo), nameof(GalleryCardInfo.Show))]
internal static class GalleryCardInfoShowPatch
{
    private static void Prefix()
    {
        Plugin.EnsureGallerySynced();
    }
}

[HarmonyPatch(typeof(GalleryCGPanelController), nameof(GalleryCGPanelController.OnEnable))]
internal static class GalleryCGPanelOnEnablePatch
{
    private static void Prefix()
    {
        Plugin.EnsureGallerySynced();
    }
}

[HarmonyPatch(typeof(Datapool), nameof(Datapool.HasModSprite))]
internal static class DatapoolHasModSpritePatch
{
    private static bool Prefix(string path, ref bool __result)
    {
        if (Plugin.IsBypassingModSprite || (!string.IsNullOrEmpty(path) && path.StartsWith(Plugin.VanillaPrefix, StringComparison.Ordinal)))
        {
            __result = false;
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(Datapool), nameof(Datapool.LoadModSprite))]
internal static class DatapoolLoadModSpritePatch
{
    private static bool Prefix(string path, ref Sprite __result)
    {
        if (Plugin.IsBypassingModSprite || (!string.IsNullOrEmpty(path) && path.StartsWith(Plugin.VanillaPrefix, StringComparison.Ordinal)))
        {
            __result = null;
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(Datapool), nameof(Datapool.LoadSprite))]
internal static class DatapoolLoadSpritePatch
{
    private static void Prefix(ref string res, out bool __state)
    {
        __state = false;
        if (!string.IsNullOrEmpty(res) && res.StartsWith(Plugin.VanillaPrefix, StringComparison.Ordinal))
        {
            res = res.Substring(Plugin.VanillaPrefix.Length);
            Plugin.PushBypassModSprite();
            __state = true;
        }
    }

    private static void Finalizer(bool __state)
    {
        if (__state) Plugin.PopBypassModSprite();
    }
}

[HarmonyPatch(typeof(Datapool), nameof(Datapool.GetCardSprite))]
internal static class DatapoolGetCardSpritePatch
{
    private static void Prefix(ref string res, out bool __state)
    {
        __state = false;
        if (!string.IsNullOrEmpty(res) && res.StartsWith(Plugin.VanillaPrefix, StringComparison.Ordinal))
        {
            res = res.Substring(Plugin.VanillaPrefix.Length);
            Plugin.PushBypassModSprite();
            __state = true;
        }
    }

    private static void Finalizer(bool __state)
    {
        if (__state) Plugin.PopBypassModSprite();
    }
}

[HarmonyPatch(typeof(UIImageExtensions), nameof(UIImageExtensions.LoadSprite))]
internal static class UIImageExtensionsLoadSpritePatch
{
    private static void Prefix(ref string name, out bool __state)
    {
        __state = false;
        if (!string.IsNullOrEmpty(name) && name.StartsWith(Plugin.VanillaPrefix, StringComparison.Ordinal))
        {
            name = name.Substring(Plugin.VanillaPrefix.Length);
            Plugin.PushBypassModSprite();
            __state = true;
        }
    }

    private static void Finalizer(bool __state)
    {
        if (__state) Plugin.PopBypassModSprite();
    }
}
