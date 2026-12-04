using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.UI;
using EFT.UI.Screens;
using Fika.Core.Main.Utils;
using Fika.Core.Networking;
using UnityEngine;

namespace GroveCoopFixes
{
    // Ping + packet loss display (players and a hosting player; not the headless).
    //  - in raid: a small line top left with this PC's round trip to the raid host and the packets lost. A loss is kept on
    //    screen for 30 s (highest 2-second window of the last 30 s), so a short spike can still be seen.
    //  - after the raid (raid summary screen): "CONNECTION THIS RAID" card - average ping, jitter (average change of the
    //    ping), packet loss, a ping graph of the whole raid and a short verdict.
    // Numbers = LiteNetLib's own counters of the connection to the host (Fika keeps them on); read every 2 s, nothing is
    // sent over the network. The raid host's own PC has no network delay: it shows "YOU HOST".
    internal sealed class NetHud : MonoBehaviour
    {

        // live
        private float _next;
        private long _lastSent, _lastLost;
        private bool _host, _inRaid;
        private int _ping, _shownPing;
        private readonly Queue<KeyValuePair<float, float>> _loss = new Queue<KeyValuePair<float, float>>();   // (time, % of a 2 s window)
        private readonly Queue<int> _recent = new Queue<int>();

        // whole raid
        private readonly List<int> _pings = new List<int>();
        private long _rSent, _rLost;
        private double _jitSum;
        private int _jitN, _spikes;
        private float _worstLoss;
        private Summary _last;

        private sealed class Summary
        {
            public int AvgPing, MinPing, MaxPing, Minutes, Spikes;
            public float Jitter, Loss, WorstLoss;
            public int[] Graph;
            public string Grade, Tip;
            public Color GradeColor;
        }

        public static void Create(GameObject host)
        {
            host.AddComponent<NetHud>();
            Plugin.Log.LogInfo("Network display active (ping / packet loss in raid, connection card after the raid).");
        }

        private void Update()
        {
            var now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 2f;
            try { Tick(now); } catch { }
        }

        private void Tick(float now)
        {
            var world = Singleton<GameWorld>.Instance;
            var raid = world != null && !(world is HideoutGameWorld) && world.MainPlayer != null;
            if (!raid)
            {
                if (_inRaid) Finish();
                return;
            }
            if (!_inRaid) Begin();
            _host = FikaBackendUtils.IsServer;
            if (_host || !Singleton<FikaClient>.Instantiated) return;
            var peer = Singleton<FikaClient>.Instance.ServerConnection;
            if (peer == null) return;

            _ping = peer.RoundTripTime;
            _recent.Enqueue(_ping);
            while (_recent.Count > 3) _recent.Dequeue();
            var sum = 0; foreach (var p in _recent) sum += p;
            _shownPing = sum / _recent.Count;

            var st = peer.Statistics;
            long sent = st.PacketsSent, lost = st.PacketLoss;
            if (_lastSent > 0 && sent >= _lastSent)
            {
                long ds = sent - _lastSent, dl = Math.Max(0, lost - _lastLost);
                var pct = ds > 0 ? Mathf.Clamp(100f * dl / ds, 0f, 100f) : 0f;
                _loss.Enqueue(new KeyValuePair<float, float>(now, pct));
                _rSent += ds; _rLost += dl;
                if (pct > 0f) _spikes++;
                if (pct > _worstLoss) _worstLoss = pct;
            }
            _lastSent = sent; _lastLost = lost;
            while (_loss.Count > 0 && now - _loss.Peek().Key > 30f) _loss.Dequeue();

            if (_pings.Count > 0) { _jitSum += Math.Abs(_ping - _pings[_pings.Count - 1]); _jitN++; }
            if (_pings.Count < 4000) _pings.Add(_ping);
        }

        private float HeldLoss()
        {
            var m = 0f;
            foreach (var kv in _loss) if (kv.Value > m) m = kv.Value;
            return m;
        }

        private void Begin()
        {
            _inRaid = true;
            _last = null;
            _loss.Clear(); _recent.Clear(); _pings.Clear();
            _lastSent = _lastLost = _rSent = _rLost = 0;
            _jitSum = 0; _jitN = _spikes = 0; _worstLoss = 0f; _ping = _shownPing = 0;
        }

        private void Finish()
        {
            _inRaid = false;
            if (_host || _pings.Count < 15) { _last = null; return; }    // under 30 s of data: nothing worth showing
            var s = new Summary();
            long total = 0; s.MinPing = int.MaxValue;
            foreach (var p in _pings) { total += p; if (p < s.MinPing) s.MinPing = p; if (p > s.MaxPing) s.MaxPing = p; }
            s.AvgPing = (int)(total / _pings.Count);
            s.Jitter = _jitN > 0 ? (float)(_jitSum / _jitN) : 0f;
            s.Loss = _rSent > 0 ? 100f * _rLost / _rSent : 0f;
            s.WorstLoss = _worstLoss;
            s.Spikes = _spikes;
            s.Minutes = Mathf.RoundToInt(_pings.Count * 2f / 60f);
            // graph: up to 60 bars, each the average of its part of the raid
            var bars = Math.Min(60, _pings.Count);
            s.Graph = new int[bars];
            for (var i = 0; i < bars; i++)
            {
                int a = i * _pings.Count / bars, b = Math.Max(a + 1, (i + 1) * _pings.Count / bars);
                long t = 0; for (var j = a; j < b; j++) t += _pings[j];
                s.Graph[i] = (int)(t / (b - a));
            }
            if (s.Loss < 0.5f && s.AvgPing < 80 && s.Jitter < 10f) { s.Grade = "EXCELLENT"; s.GradeColor = Green; s.Tip = "Smooth connection the whole raid."; }
            else if (s.Loss < 1.5f && s.AvgPing < 130 && s.Jitter < 25f) { s.Grade = "GOOD"; s.GradeColor = Green; s.Tip = "Good connection - small bumps only."; }
            else if (s.Loss < 4f && s.AvgPing < 200) { s.Grade = "FAIR"; s.GradeColor = Amber; s.Tip = s.Loss >= 1.5f ? "Some packets were lost - a cable instead of Wi-Fi usually fixes this." : "Your ping moved a lot - close downloads / streams while playing."; }
            else { s.Grade = "POOR"; s.GradeColor = Red; s.Tip = s.Loss >= 4f ? "Many packets lost: desync and rubber-banding likely. Use a cable, check Wi-Fi and other downloads." : "High ping: shots and loot may react late. Check other downloads and your internet."; }
            _last = s;
            Plugin.Log.LogInfo($"Connection this raid: ping {s.AvgPing} ms (best {s.MinPing}, worst {s.MaxPing}), jitter {s.Jitter:0.0} ms, loss {s.Loss:0.00}% ({s.Spikes} spikes), {s.Minutes} min - {s.Grade}.");
        }

        // ---------------------------------------------------------------- drawing
        private static readonly Color Green = new Color(0.42f, 0.82f, 0.50f), Amber = new Color(0.93f, 0.72f, 0.33f), Red = new Color(0.92f, 0.36f, 0.32f);
        private static readonly Color Panel = new Color(0.06f, 0.07f, 0.09f, 0.86f), Dim = new Color(1f, 1f, 1f, 0.55f);
        private static Color PingColor(int ms) => ms <= 70 ? Green : ms <= 130 ? Amber : Red;
        private static Color LossColor(float pct) => pct < 0.5f ? Green : pct < 2f ? Amber : Red;
        private static Color JitterColor(float ms) => ms < 10f ? Green : ms < 25f ? Amber : Red;
        private static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);

        private readonly Dictionary<Color, Texture2D> _tex = new Dictionary<Color, Texture2D>();
        private Texture2D Tex(Color c)
        {
            if (_tex.TryGetValue(c, out var t) && t != null) return t;
            t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c); t.Apply();
            return _tex[c] = t;
        }

        private GUIStyle _style;
        private float _styleScale;
        private GUIStyle Style(int size, bool bold, TextAnchor anchor, Color color, float scale)
        {
            if (_style == null || !Mathf.Approximately(scale, _styleScale))
            {
                _styleScale = scale;
                _style = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = false, clipping = TextClipping.Overflow };
            }
            _style.fontSize = Mathf.RoundToInt(size * scale);
            _style.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            _style.alignment = anchor;
            _style.normal.textColor = color;
            return _style;
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) return;
            try
            {
                var s = Mathf.Clamp(Screen.height / 1080f, 0.8f, 2f);
                if (_inRaid && Settings.ShowPing.Value) DrawPill(s);
                else if (!_inRaid && _last != null && Settings.ShowCard.Value && Page() == EEftScreenType.ExitStatus) DrawCard(_last, s);
            }
            catch { }
        }

        private static EEftScreenType Page()
        {
            try { return EftScreenManager.Instance?.CurrentScreenController?.ScreenType ?? EEftScreenType.None; }
            catch { return EEftScreenType.None; }
        }

        private void DrawPill(float s)
        {
            string text;
            Color dot;
            if (_host)
            {
                text = "<b>YOU HOST</b>  <color=#ffffff8c>·  no network delay</color>";
                dot = Green;
            }
            else
            {
                if (_pings.Count == 0) return;
                var held = HeldLoss();
                var lossTxt = held > 0f ? $"<color=#{Hex(LossColor(held))}>{held:0.0}%</color>" : $"<color=#{Hex(Green)}>0%</color>";
                text = $"<color=#{Hex(PingColor(_shownPing))}><b>{_shownPing}</b> ms</color>  <color=#ffffff59>|</color>  <color=#ffffff8c>LOSS</color> {lossTxt}";
                dot = held >= 2f || _shownPing > 130 ? Red : held > 0f || _shownPing > 70 ? Amber : Green;
            }
            var st = Style(13, false, TextAnchor.MiddleLeft, Color.white, s);
            var w = st.CalcSize(new GUIContent(text)).x + 30f * s;
            var r = new Rect(14f * s, 10f * s, w, 22f * s);
            GUI.DrawTexture(r, Tex(Panel));
            GUI.DrawTexture(new Rect(r.x, r.y, 2f * s, r.height), Tex(dot));
            GUI.DrawTexture(new Rect(r.x + 10f * s, r.y + r.height / 2f - 3f * s, 6f * s, 6f * s), Tex(dot));
            GUI.Label(new Rect(r.x + 22f * s, r.y, w, r.height), text, st);
        }

        private void DrawCard(Summary m, float s)
        {
            float w = 440f * s, h = 262f * s;
            var r = new Rect(Screen.width - w - 40f * s, 140f * s, w, h);
            GUI.DrawTexture(r, Tex(Panel));
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 3f * s), Tex(m.GradeColor));
            float pad = 18f * s, x = r.x + pad, y = r.y + 14f * s, iw = r.width - 2 * pad;

            GUI.Label(new Rect(x, y, iw, 20f * s), "CONNECTION THIS RAID", Style(13, true, TextAnchor.MiddleLeft, Dim, s));
            // grade chip
            var chip = Style(12, true, TextAnchor.MiddleCenter, new Color(0.06f, 0.07f, 0.09f), s);
            var cw = chip.CalcSize(new GUIContent(m.Grade)).x + 18f * s;
            var cr = new Rect(r.xMax - pad - cw, y, cw, 20f * s);
            GUI.DrawTexture(cr, Tex(m.GradeColor));
            GUI.Label(cr, m.Grade, chip);
            y += 30f * s;

            // three tiles
            float tw = (iw - 2 * 10f * s) / 3f, th = 74f * s;
            Tile(new Rect(x, y, tw, th), "AVG PING", m.AvgPing + "<size=" + Mathf.RoundToInt(13 * s) + "> ms</size>", PingColor(m.AvgPing), $"best {m.MinPing}  ·  worst {m.MaxPing}", s);
            Tile(new Rect(x + tw + 10f * s, y, tw, th), "JITTER", m.Jitter.ToString("0.0") + "<size=" + Mathf.RoundToInt(13 * s) + "> ms</size>", JitterColor(m.Jitter), m.Jitter < 10f ? "steady" : m.Jitter < 25f ? "a bit uneven" : "very uneven", s);
            Tile(new Rect(x + 2 * (tw + 10f * s), y, tw, th), "PACKET LOSS", m.Loss.ToString(m.Loss < 10f ? "0.0" : "0") + "<size=" + Mathf.RoundToInt(13 * s) + ">%</size>", LossColor(m.Loss),
                m.Spikes == 0 ? "none lost" : $"{m.Spikes} spike{(m.Spikes == 1 ? "" : "s")} · worst {m.WorstLoss:0}%", s);
            y += th + 12f * s;

            // ping graph
            GUI.Label(new Rect(x, y, iw, 16f * s), $"PING OVER THE RAID  ·  {m.Minutes} min", Style(11, true, TextAnchor.MiddleLeft, Dim, s));
            y += 18f * s;
            float gh = 46f * s;
            GUI.DrawTexture(new Rect(x, y, iw, gh), Tex(new Color(1f, 1f, 1f, 0.04f)));
            var top = Mathf.Max(100, m.MaxPing);
            float bw = iw / m.Graph.Length;
            for (var i = 0; i < m.Graph.Length; i++)
            {
                var bh = Mathf.Max(2f * s, gh * m.Graph[i] / top);
                GUI.DrawTexture(new Rect(x + i * bw + 0.5f, y + gh - bh, Mathf.Max(1f, bw - 1.5f), bh), Tex(PingColor(m.Graph[i])));
            }
            y += gh + 8f * s;
            GUI.Label(new Rect(x, y, iw, 18f * s), m.Tip, Style(12, false, TextAnchor.MiddleLeft, new Color(1f, 1f, 1f, 0.8f), s));
        }

        private void Tile(Rect r, string title, string value, Color color, string sub, float s)
        {
            GUI.DrawTexture(r, Tex(new Color(1f, 1f, 1f, 0.05f)));
            GUI.DrawTexture(new Rect(r.x, r.y, 2f * s, r.height), Tex(color));
            GUI.Label(new Rect(r.x + 10f * s, r.y + 6f * s, r.width - 14f * s, 14f * s), title, Style(10, true, TextAnchor.MiddleLeft, Dim, s));
            GUI.Label(new Rect(r.x + 10f * s, r.y + 22f * s, r.width - 14f * s, 30f * s), $"<color=#{Hex(color)}>{value}</color>", Style(24, true, TextAnchor.MiddleLeft, Color.white, s));
            GUI.Label(new Rect(r.x + 10f * s, r.y + 54f * s, r.width - 14f * s, 14f * s), sub, Style(10, false, TextAnchor.MiddleLeft, Dim, s));
        }
    }
}
