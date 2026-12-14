using System;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.UI;
using Fika.Core.Main.Utils;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace GroveCoopFixes
{
    // FORCE REJOIN in the raid's Escape menu, right under LEAVE GAME (a copy of that button, so it looks like the game's own).
    // The player leaves the raid WITHOUT ending it (HostLostMenu: no raid result, no "player left" to Fika), and the REJOIN
    // screen in the menu rejoins at once (RaidLock). The host sends a fresh copy of the raid: players, bodies, loot, doors,
    // inventories - which clears desyncs that are only on this player's screen. The character stays in the raid meanwhile.
    // Grey (with the reason) for the raid host (the raid runs on that PC), when dead, or without the server part.
    internal static class ForceRejoin
    {
        private const string Name = "GroveCoopFixes_ForceRejoin";
        private static float _autoRejoinUntil = -1f;

        // RaidLock asks this when its REJOIN / LEAVE screen opens: true = press REJOIN by itself (once).
        internal static bool TakeAutoRejoin()
        {
            var ok = _autoRejoinUntil > 0f && Time.unscaledTime <= _autoRejoinUntil;
            _autoRejoinUntil = -1f;
            return ok;
        }

        internal static void Apply(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(MenuScreen), "ChangeScreenInGameStatus", new[] { typeof(bool) });
                if (target == null || AccessTools.Field(typeof(MenuScreen), "_disconnectButton") == null)
                {
                    Plugin.Log.LogWarning("FORCE REJOIN: the raid menu code was not found (game changed) - no button.");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(ForceRejoin), nameof(MenuPostfix)));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("FORCE REJOIN not available: " + ex.Message);
            }
        }

        private static void MenuPostfix(MenuScreen __instance, bool minimized)
        {
            try
            {
                var leave = __instance._disconnectButton;
                var resume = __instance._hideScreenButton;
                if (leave == null) return;
                var parent = leave.transform.parent;
                var existing = parent.Find(Name);
                var caption = existing != null ? existing.GetComponent<Caption>() : null;
                if (!minimized)
                {
                    if (existing != null) existing.gameObject.SetActive(false);
                    caption?.RestoreLayout();   // the normal menu keeps the game's own layout
                    return;
                }
                DefaultUIButton button;
                if (existing == null)
                {
                    var copy = UnityEngine.Object.Instantiate(leave.gameObject, parent, false);
                    copy.name = Name;
                    button = copy.GetComponent<DefaultUIButton>();
                    button.OnClick.RemoveAllListeners();
                    button.OnClick.AddListener(OnClicked);
                    caption = copy.AddComponent<Caption>();
                    caption.BindButton(button);
                    SetWord(button, "FORCE REJOIN");
                }
                else
                {
                    button = existing.GetComponent<DefaultUIButton>();
                    caption?.BindButton(button);
                }
                button.gameObject.SetActive(true);
                var why = WhyNot();
                button.Interactable = why == null;
                if (why != null) button.SetDisabledTooltip(why);
                if (caption != null)
                {
                    caption.Text = why == null ? "May fix a desync: reloads the raid from the host" : why;
                    caption.Allowed = why == null;
                    // Order top-to-bottom: RESUME -> FORCE REJOIN -> DISCONNECT, keeping the exact game spacing.
                    caption.Place(leave.transform, resume != null ? resume.transform : null);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("FORCE REJOIN button not shown: " + ex.Message);
            }
        }

        // null = allowed, else the reason shown on the grey button
        private static string WhyNot()
        {
            if (FikaBackendUtils.IsServer) return "You host this raid: it runs on your PC, so it can't be rejoined";
            if (!ServerPart.Available) return "Needs Grove Coop Fixes on the server";
            if (!HostLostMenu.Available) return "Not available with this Fika version";
            var me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
            if (me == null || me.HealthController == null || !me.HealthController.IsAlive) return "Not possible while dead or downed";
            return null;
        }

        private static void OnClicked()
        {
            var why = WhyNot();
            if (why != null)
            {
                RaidLock.Notify(why + ".");
                return;
            }
            const string text =
                "FORCE REJOIN leaves the raid and joins it again at once. The host sends you a fresh copy of the raid, which may fix a desync: " +
                "items you can't see or pick up, a teammate's gear shown wrong, invisible players, doors in the wrong state.\n\n" +
                "Your character STAYS in the raid while you reload (about 30-60 seconds): find a safe spot first.\n" +
                "Nothing is lost or saved: your gear stays exactly as it is in the raid.";
            try
            {
                ItemUiContext.Instance.ShowMessageWindow(text, Confirmed, () => { }, "FORCE REJOIN");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("FORCE REJOIN confirmation failed: " + ex.Message);
            }
        }

        private static void Confirmed()
        {
            if (WhyNot() != null) return;
            if (_autoRejoinUntil > 0f && Time.unscaledTime <= _autoRejoinUntil) return;   // already on its way (double click)
            _autoRejoinUntil = Time.unscaledTime + 180f;
            Plugin.Log.LogWarning("FORCE REJOIN confirmed by the player.");
            if (!HostLostMenu.Leave())
            {
                _autoRejoinUntil = -1f;
                RaidLock.Notify("FORCE REJOIN failed - nothing changed, you are still in the raid.");
                return;
            }
            // Black "Rejoining" screen from now until the loading screen: the main menu never shows in between.
            RejoinCover.Show("Rejoining your raid");
        }

        private static void SetWord(DefaultUIButton button, string word)
        {
            try
            {
                var label = AccessTools.Field(typeof(DefaultUIButton), "_headerLabel")?.GetValue(button) as TMP_Text;
                button.SetRawText(word, label != null ? (int)label.fontSize : 36);
            }
            catch
            {
                // the copied words stay
            }
        }

        // Small line under the button: what it does, or why it is grey.
        private sealed class Caption : MonoBehaviour
        {
            private static readonly FieldInfo HeaderField = AccessTools.Field(typeof(DefaultUIButton), "_headerLabel");

            internal string Text = "";
            internal bool Allowed;
            private GUIStyle _style;
            private Transform _leave, _resume;
            private Vector3 _leaveHome, _resumeHome;
            private int _leaveSibling, _resumeSibling;
            private bool _layoutKnown;
            private TMP_Text _headerLabel;
            private TMP_Text[] _otherLabels;
            private CanvasGroup[] _canvasGroups;

            // Crisp Tarkov orange matching the menu text weight (never muddy or double-rendered over _sizeLabel).
            private static readonly Color CleanOrange = new Color(1f, 0.56f, 0.14f, 1f);
            private static readonly Color HostOrange = new Color(0.95f, 0.54f, 0.18f, 0.88f);
            private static readonly Color HiddenSize = new Color(1f, 1f, 1f, 0f);

            internal void BindButton(DefaultUIButton button)
            {
                if (button == null) return;
                _headerLabel = HeaderField?.GetValue(button) as TMP_Text;
                if (_headerLabel == null) _headerLabel = GetComponentInChildren<TMP_Text>(true);
                var all = GetComponentsInChildren<TMP_Text>(true);
                _otherLabels = all.Where(t => t != null && !ReferenceEquals(t, _headerLabel)).ToArray();
                _canvasGroups = GetComponentsInChildren<CanvasGroup>(true);
            }

            internal void Place(Transform leave, Transform resume)
            {
                if (leave == null) return;
                if (!_layoutKnown)
                {
                    _leave = leave;
                    _leaveHome = leave.localPosition;
                    _leaveSibling = leave.GetSiblingIndex();
                    _resume = resume;
                    if (resume != null)
                    {
                        _resumeHome = resume.localPosition;
                        _resumeSibling = resume.GetSiblingIndex();
                    }
                    _layoutKnown = true;
                }

                var hasResume = _resume != null;
                var topY = hasResume ? Math.Max(_leaveHome.y, _resumeHome.y) : _leaveHome.y;
                var gap = hasResume ? Mathf.Abs(_leaveHome.y - _resumeHome.y) : 0f;
                if (gap < 20f) gap = Mathf.Max(60f, ((leave as RectTransform)?.rect.height ?? 60f) * 1.6f);

                if (hasResume)
                {
                    _resume.localPosition = new Vector3(_resumeHome.x, topY, _resumeHome.z);
                    transform.localPosition = new Vector3(_leaveHome.x, topY - gap, _leaveHome.z);
                    _leave.localPosition = new Vector3(_leaveHome.x, topY - 2f * gap, _leaveHome.z);

                    var firstIdx = Math.Min(_resumeSibling, _leaveSibling);
                    _resume.SetSiblingIndex(firstIdx);
                    transform.SetSiblingIndex(firstIdx + 1);
                    _leave.SetSiblingIndex(firstIdx + 2);
                }
                else
                {
                    transform.localPosition = new Vector3(_leaveHome.x, _leaveHome.y - gap, _leaveHome.z);
                }
            }

            internal void RestoreLayout()
            {
                if (!_layoutKnown) return;
                if (_resume != null)
                {
                    _resume.localPosition = _resumeHome;
                    _resume.SetSiblingIndex(_resumeSibling);
                }
                if (_leave != null)
                {
                    _leave.localPosition = _leaveHome;
                    _leave.SetSiblingIndex(_leaveSibling);
                }
            }

            private void OnDisable()
            {
                RestoreLayout();
            }

            // Color ONLY _headerLabel and keep the sizing twin (_sizeLabel) invisible so the text stays crisp and un-doubled.
            private void LateUpdate()
            {
                try
                {
                    if (_otherLabels != null)
                    {
                        for (var i = 0; i < _otherLabels.Length; i++)
                            if (_otherLabels[i] != null && _otherLabels[i].color != HiddenSize) _otherLabels[i].color = HiddenSize;
                    }

                    if (_canvasGroups != null)
                    {
                        for (var i = 0; i < _canvasGroups.Length; i++)
                            if (_canvasGroups[i] != null && _canvasGroups[i].alpha < 0.99f) _canvasGroups[i].alpha = 1f;
                    }

                    if (_headerLabel != null)
                    {
                        var c = Allowed ? CleanOrange : HostOrange;
                        if (_headerLabel.color != c) _headerLabel.color = c;
                    }
                }
                catch
                {
                    // colour only
                }
            }

            private void OnGUI()
            {
                if (string.IsNullOrEmpty(Text)) return;
                try
                {
                    var rt = transform as RectTransform;
                    var canvas = GetComponentInParent<Canvas>()?.rootCanvas;
                    if (rt == null || canvas == null) return;
                    var cam = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                    var corners = new Vector3[4];
                    rt.GetWorldCorners(corners);
                    var bl = RectTransformUtility.WorldToScreenPoint(cam, corners[0]);
                    var br = RectTransformUtility.WorldToScreenPoint(cam, corners[3]);
                    var k = Mathf.Clamp(UnityEngine.Screen.height / 1080f, 0.7f, 2f);
                    if (_style == null) _style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperCenter, wordWrap = false };
                    _style.fontSize = Mathf.RoundToInt(13 * k);
                    _style.normal.textColor = Allowed ? new Color(0.93f, 0.66f, 0.38f, 0.95f) : new Color(0.72f, 0.72f, 0.70f, 0.85f);
                    // GUI y runs top-down, screen points bottom-up
                    var y = UnityEngine.Screen.height - bl.y + 2f * k;
                    var cx = (bl.x + br.x) / 2f;
                    var w = 520f * k;
                    GUI.Label(new Rect(cx - w / 2f, y, w, 22f * k), Text, _style);
                }
                catch
                {
                    // only a hint
                }
            }
        }
    }
}
