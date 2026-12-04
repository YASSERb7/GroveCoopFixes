using System;
using System.Linq;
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
                    caption?.RestoreResume();   // the normal menu keeps the game's own layout
                    return;
                }
                DefaultUIButton button;
                if (existing == null)
                {
                    var copy = UnityEngine.Object.Instantiate(leave.gameObject, parent, false);
                    copy.name = Name;
                    copy.transform.SetSiblingIndex(leave.transform.GetSiblingIndex() + 1);
                    button = copy.GetComponent<DefaultUIButton>();
                    button.OnClick.RemoveAllListeners();
                    button.OnClick.AddListener(OnClicked);
                    caption = copy.AddComponent<Caption>();
                    SetWord(button, "FORCE REJOIN");
                }
                else
                {
                    button = existing.GetComponent<DefaultUIButton>();
                }
                button.gameObject.SetActive(true);
                var why = WhyNot();
                button.Interactable = why == null;
                if (why != null) button.SetDisabledTooltip(why);
                if (caption != null)
                {
                    caption.Text = why == null ? "May fix a desync: reloads the raid from the host" : why;
                    caption.Allowed = why == null;
                    // The buttons here are placed by hand (no layout group): FORCE REJOIN goes one button-gap under LEAVE
                    // GAME, and RESUME moves down by the same gap, so the spacing stays even.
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
            }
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
            internal string Text = "";
            internal bool Allowed;
            private GUIStyle _style;
            private Transform _resume;
            private Vector3 _resumeHome;
            private bool _resumeKnown;
            private TMP_Text[] _labels;

            // the orange of Fika's "Welcome to Fika" banner; greyed when the button is not available
            private static readonly Color Amber = new Color(0.86f, 0.47f, 0.13f, 1f);
            private static readonly Color AmberDim = new Color(0.86f, 0.47f, 0.13f, 0.42f);

            internal void Place(Transform leave, Transform resume)
            {
                if (resume != null && !_resumeKnown)
                {
                    _resume = resume;
                    _resumeHome = resume.localPosition;
                    _resumeKnown = true;
                }
                var leavePos = leave.localPosition;
                var gap = _resumeKnown ? leavePos.y - _resumeHome.y : 0f;
                if (gap < 20f) gap = Mathf.Max(60f, ((leave as RectTransform)?.rect.height ?? 60f) * 1.6f);
                transform.localPosition = new Vector3(leavePos.x, leavePos.y - gap, leavePos.z);
                if (_resumeKnown) _resume.localPosition = new Vector3(_resumeHome.x, leavePos.y - 2f * gap, _resumeHome.z);
            }

            internal void RestoreResume()
            {
                if (_resumeKnown && _resume != null) _resume.localPosition = _resumeHome;
            }

            private void OnDisable()
            {
                RestoreResume();
            }

            // after the button's own hover / state colours: our colour wins
            private void LateUpdate()
            {
                try
                {
                    if (_labels == null || _labels.Length == 0) _labels = GetComponentsInChildren<TMP_Text>(true);
                    var c = Allowed ? Amber : AmberDim;
                    foreach (var l in _labels)
                        if (l != null && l.color != c) l.color = c;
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
