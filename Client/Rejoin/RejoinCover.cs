using System;
using Comfort.Common;
using EFT;
using EFT.UI;
using EFT.UI.Screens;
using UnityEngine;
using UnityEngine.UI;

namespace GroveCoopFixes
{
    // FORCE REJOIN / REJOIN: a black "Rejoining your raid..." screen from the click until the game's own loading screen,
    // so the main menu (Character, Traders, ...) never shows or takes a click in between. An invisible full-screen panel
    // swallows clicks; the picture itself is drawn with IMGUI, which is always on top of the game's menus.
    // It never stays for good: it closes on the loading screen, when the rejoin/leave screen opens, or after 120 s.
    internal sealed class RejoinCover : MonoBehaviour
    {
        internal static RejoinCover Instance;

        private const float MaxSeconds = 120f;

        private bool _on;
        private float _shownAt;
        private bool _sawNoRaid;
        private string _text = "";
        private GameObject _blocker;
        private GUIStyle _big, _small;
        private Texture2D _black;

        internal static bool Create(GameObject host)
        {
            Instance = host.AddComponent<RejoinCover>();
            return true;
        }

        internal static void Show(string text)
        {
            try { Instance?.Open(text); }
            catch (Exception ex) { Plugin.Log.LogWarning("Rejoin cover not shown: " + ex.Message); }
        }

        internal static void Hide(string why)
        {
            try { Instance?.Close(why); }
            catch (Exception ex) { Plugin.Log.LogWarning("Rejoin cover not closed cleanly: " + ex.Message); }
        }

        private void Open(string text)
        {
            _text = string.IsNullOrEmpty(text) ? "Rejoining your raid..." : text;
            if (_on) return;
            _on = true;
            _shownAt = Time.unscaledTime;
            _sawNoRaid = !Singleton<GameWorld>.Instantiated;
            SetBlocker(true);
            Plugin.Log.LogInfo("Rejoin cover shown: " + _text);
        }

        private void Close(string why)
        {
            if (!_on) return;
            _on = false;
            SetBlocker(false);
            Plugin.Log.LogInfo($"Rejoin cover closed after {Time.unscaledTime - _shownAt:0.0} s ({why}).");
        }

        private void Update()
        {
            if (!_on) return;
            var age = Time.unscaledTime - _shownAt;
            if (age > MaxSeconds)
            {
                Close("time limit");
                return;
            }
            if (!Singleton<GameWorld>.Instantiated) _sawNoRaid = true;
            if (age < 0.5f) return;
            var screens = EftScreenManager.Instance;
            if (screens != null && screens.CheckCurrentScreen(EEftScreenType.TimeHasCome))
            {
                Close("loading screen");
                return;
            }
            // The old raid closed and a new one exists: the rejoin is loading (some loaders skip the TimeHasCome screen).
            if (_sawNoRaid && Singleton<GameWorld>.Instantiated)
                Close("raid loading");
        }

        private void SetBlocker(bool on)
        {
            if (on)
            {
                if (_blocker != null)
                {
                    _blocker.SetActive(true);
                    return;
                }
                _blocker = new GameObject("GroveCoopFixes_RejoinCover");
                DontDestroyOnLoad(_blocker);
                var canvas = _blocker.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.overrideSorting = true;
                canvas.sortingOrder = 32000;
                _blocker.AddComponent<GraphicRaycaster>();
                var panel = new GameObject("Blocker");
                panel.transform.SetParent(_blocker.transform, false);
                var image = panel.AddComponent<Image>();
                image.color = new Color(0f, 0f, 0f, 0f); // invisible, but it takes every click
                image.raycastTarget = true;
                var rt = image.rectTransform;
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }
            else if (_blocker != null)
            {
                _blocker.SetActive(false);
            }
        }

        private void OnGUI()
        {
            if (!_on) return;
            try
            {
                GUI.depth = -10000;
                if (_black == null)
                {
                    _black = new Texture2D(1, 1);
                    _black.SetPixel(0, 0, Color.black);
                    _black.Apply();
                }
                var w = UnityEngine.Screen.width;
                var h = UnityEngine.Screen.height;
                GUI.DrawTexture(new Rect(0, 0, w, h), _black);
                var k = Mathf.Clamp(h / 1080f, 0.7f, 2f);
                if (_big == null) _big = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true, fontStyle = FontStyle.Bold };
                if (_small == null) _small = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
                _big.fontSize = Mathf.RoundToInt(30 * k);
                _big.normal.textColor = new Color(1f, 0.56f, 0.14f, 1f);
                _small.fontSize = Mathf.RoundToInt(16 * k);
                _small.normal.textColor = new Color(0.85f, 0.85f, 0.82f, 0.95f);
                var dots = new string('.', 1 + (int)(Time.unscaledTime * 2f) % 3);
                GUI.Label(new Rect(0, h / 2f - 60f * k, w, 50f * k), _text.TrimEnd('.') + dots, _big);
                GUI.Label(new Rect(w * 0.15f, h / 2f, w * 0.7f, 60f * k),
                    "Your character stays in the raid. Please wait, the loading screen comes next.", _small);
            }
            catch
            {
                // picture only
            }
        }
    }
}
