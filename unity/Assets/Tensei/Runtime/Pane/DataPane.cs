using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Board;
using Tensei.Cabinet.Sim;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Tensei.Cabinet.Pane
{
    /// <summary>
    /// The 1680×2160 data pane (50-unity-client §3.2): header, temple, roster, log, and the mode panels
    /// (vote, result, preview, offline). Built in code so the pixel layout is reviewable in one place.
    /// All numbers that the board does not show live here — except cooldown seconds, which are never shown (spec 3.8).
    /// </summary>
    public sealed class DataPane : MonoBehaviour
    {
        public const float W = 1680, H = 2160;
        public const float HeaderH = 200, TempleY = 200, TempleH = 220, RosterY = 420, RosterH = 1300, LogY = 1720, LogH = 440;

        RectTransform _root;
        TextMeshProUGUI _title, _subtitle, _clock, _countdownLabel, _countdown, _banner, _wallBadgeText;
        Image _bannerBg, _wallBadge;
        Image _templeFill, _bossFill;
        TextMeshProUGUI _templeValue, _templeInfo, _bossName, _modeLabel;
        RectTransform _bossRow, _rosterRoot, _panel;
        TextMeshProUGUI _panelTitle, _panelBody, _panelFoot;
        Image _panelBg, _panelAccent;
        readonly List<Card> _cards = new List<Card>();
        readonly TextMeshProUGUI[] _log = new TextMeshProUGUI[8];
        readonly string[] _logText = new string[8];
        readonly Color32[] _logCol = new Color32[8];
        int _logCount;
        int _lastTempleHp = -1, _lastTempleMax = -1;

        sealed class Card
        {
            public RectTransform Root;
            public Image Bg, Stripe, Face, HpFill, HpBg, Cd, CdBg, Warn;
            public TextMeshProUGUI Initial, Name, Unit, WarnText, Status;
            public readonly Image[] Items = new Image[3];
            public readonly TextMeshProUGUI[] ItemText = new TextMeshProUGUI[3];
            public float HpW;
            public int LastHp = -1, LastMax = -1, LastCdQ = -1; public bool LastDown, LastStop; public StatusMask LastStatus = (StatusMask)(-1);
        }

        public void Build(RectTransform parent)
        {
            _root = UiKit.Rect(parent, "DataPane", 0, 0, W, H);
            UiKit.Img(_root, "Bg", 0, 0, W, H, Pal.PaneBg);
            var grad = UiKit.Img(_root, "BgGrad", 0, 0, W, H, Pal.PaneBg2, UiKit.Gradient);
            grad.color = new Color32(40, 48, 84, 120);
            UiKit.Img(_root, "EdgeL", 0, 0, 6, H, Pal.GoldDim);
            UiKit.Img(_root, "EdgeL2", 6, 0, 2, H, new Color32(0, 0, 0, 160));

            // ---- header 0,0,1680,200
            var header = UiKit.Rect(_root, "Header", 0, 0, W, HeaderH);
            UiKit.Img(header, "HeaderBg", 8, 0, W - 8, HeaderH, new Color32(10, 12, 22, 255));
            UiKit.Img(header, "HeaderRule", 40, HeaderH - 6, W - 80, 3, Pal.GoldDim);
            _title = UiKit.Text(header, "Title", 48, 24, 1060, 90, 64, Pal.Text, UiKit.Bold);
            _subtitle = UiKit.Text(header, "Subtitle", 48, 116, 1060, 56, 34, Pal.TextDim);
            _wallBadge = UiKit.Img(header, "WallBadge", 1000, 34, 112, 72, Pal.Red, UiKit.RoundSmall, true);
            _wallBadgeText = UiKit.Text(_wallBadge.transform, "Text", 0, 0, 112, 72, 46, Pal.Text, UiKit.Bold, TextAlignmentOptions.Center);
            _wallBadgeText.text = "壁";
            _clock = UiKit.Text(header, "Clock", 1140, 20, 500, 60, 40, Pal.TextDim, UiKit.Regular, TextAlignmentOptions.MidlineRight);
            _countdownLabel = UiKit.Text(header, "CountdownLabel", 1140, 84, 500, 40, 28, Pal.TextDim, UiKit.Regular, TextAlignmentOptions.MidlineRight);
            _countdown = UiKit.Text(header, "Countdown", 1140, 120, 500, 64, 54, Pal.Gold, UiKit.Bold, TextAlignmentOptions.MidlineRight);
            _bannerBg = UiKit.Img(header, "Banner", 8, 0, W - 8, HeaderH, Pal.Red);
            _banner = UiKit.Text(_bannerBg.transform, "Text", 40, 0, W - 88, HeaderH, 52, Pal.Text, UiKit.Bold, TextAlignmentOptions.Center);
            _banner.textWrappingMode = TextWrappingModes.Normal;
            _banner.overflowMode = TextOverflowModes.Truncate;
            _bannerBg.gameObject.SetActive(false);

            // ---- temple 0,200,1680,220
            var temple = UiKit.Rect(_root, "Temple", 0, TempleY, W, TempleH);
            UiKit.Text(temple, "Label", 80, 20, 200, 56, 40, Pal.Gold, UiKit.Bold).text = "神殿";
            _templeValue = UiKit.Text(temple, "Value", 1200, 20, 400, 56, 48, Pal.Text, UiKit.Bold, TextAlignmentOptions.MidlineRight);
            UiKit.Img(temple, "BarBg", 80, 84, 1520, 64, new Color32(8, 10, 16, 255), UiKit.RoundSmall, true);
            _templeFill = UiKit.Img(temple, "BarFill", 84, 88, 1512, 56, Pal.Green, UiKit.RoundSmall, true);
            _templeInfo = UiKit.Text(temple, "Info", 80, 156, 900, 50, 32, Pal.TextDim);
            _modeLabel = UiKit.Text(temple, "Mode", 980, 156, 620, 50, 32, Pal.Gold, UiKit.Bold, TextAlignmentOptions.MidlineRight);
            _bossRow = UiKit.Rect(temple, "Boss", 0, 156, W, 60);
            _bossName = UiKit.Text(_bossRow, "Name", 80, 0, 360, 56, 34, new Color32(255, 140, 120, 255), UiKit.Bold);
            UiKit.Img(_bossRow, "BarBg", 440, 14, 1160, 30, new Color32(8, 10, 16, 255), UiKit.RoundSmall, true);
            _bossFill = UiKit.Img(_bossRow, "BarFill", 444, 18, 1152, 22, Pal.Red, UiKit.RoundSmall, true);
            _bossRow.gameObject.SetActive(false);

            // ---- roster 0,420,1680,1300
            _rosterRoot = UiKit.Rect(_root, "Roster", 0, RosterY, W, RosterH);

            // ---- log 0,1720,1680,440
            var log = UiKit.Rect(_root, "Log", 0, LogY, W, LogH);
            UiKit.Img(log, "LogBg", 24, 8, W - 48, LogH - 24, new Color32(8, 10, 18, 230), UiKit.Round, true);
            UiKit.Img(log, "LogRule", 40, 8, W - 80, 3, Pal.GoldDim);
            for (int k = 0; k < 8; k++)
            {
                _log[k] = UiKit.Text(log, "Line" + k, 56, 28 + k * 48, W - 112, 48, 34, Pal.Text);
                _log[k].text = "";
            }

            // ---- mode panel (vote / result / preview / offline) over the roster area
            _panel = UiKit.Rect(_root, "Panel", 40, RosterY + 60, W - 80, 1060);
            _panelBg = UiKit.Img(_panel, "Bg", 0, 0, W - 80, 1060, new Color32(10, 12, 22, 245), UiKit.Round, true);
            _panelAccent = UiKit.Img(_panel, "Accent", 0, 0, W - 80, 12, Pal.Gold, UiKit.RoundSmall, true);
            _panelTitle = UiKit.Text(_panel, "Title", 40, 60, W - 160, 200, 150, Pal.Gold, UiKit.Serif, TextAlignmentOptions.Center);
            _panelBody = UiKit.Text(_panel, "Body", 60, 280, W - 200, 640, 48, Pal.Text, UiKit.Regular, TextAlignmentOptions.Top);
            _panelBody.textWrappingMode = TextWrappingModes.Normal;
            _panelBody.overflowMode = TextOverflowModes.Truncate;
            _panelBody.lineSpacing = 12;
            _panelFoot = UiKit.Text(_panel, "Foot", 60, 940, W - 200, 90, 40, Pal.TextDim, UiKit.Regular, TextAlignmentOptions.Center);
            _panel.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------------ header
        public void SetStage(MapInfo map, int attempt)
        {
            if (map == null) { _title.text = "クラス転移タワーディフェンス"; _subtitle.text = ""; _wallBadge.gameObject.SetActive(false); return; }
            _title.text = $"第{map.Act}幕 第{map.Index}ステージ　{map.Name}";
            _subtitle.text = attempt > 1 ? $"{attempt}回目の挑戦" : "はじめての挑戦";
            _wallBadge.gameObject.SetActive(map.Wall);
            // badge sits right after the title text
            float tw = Mathf.Min(_title.GetPreferredValues(_title.text).x, 1000f);
            ((RectTransform)_wallBadge.transform).anchoredPosition = new Vector2(48 + tw + 24, -34);
        }

        public void SetClock(string clock, string label, string value)
        {
            if (_clock.text != clock) _clock.text = clock;
            if (_countdownLabel.text != label) _countdownLabel.text = label;
            if (_countdown.text != value) _countdown.text = value;
        }

        public void SetBanner(string text, Color32 colour)
        {
            bool on = !string.IsNullOrEmpty(text);
            _bannerBg.gameObject.SetActive(on);
            if (on) { _banner.text = text; _bannerBg.color = colour; }
        }

        public string BannerText => _bannerBg.gameObject.activeSelf ? _banner.text : null;
        public void SetModeLabel(string s) { if (_modeLabel.text != s) _modeLabel.text = s; }

        // ------------------------------------------------------------------ temple
        public void SetTemple(int hp, int max, string info)
        {
            if (hp != _lastTempleHp || max != _lastTempleMax)
            {
                _lastTempleHp = hp; _lastTempleMax = max;
                float f = max > 0 ? hp / (float)max : 0f;
                UiKit.SetFill(_templeFill, f, 1512);
                _templeFill.color = f > 0.5f ? Pal.Green : f > 0.25f ? new Color32(240, 200, 60, 255) : Pal.Red;
                _templeFill.enabled = f > 0f;
                _templeValue.text = max > 0 ? $"{hp}/{max}" : "";
            }
            if (_templeInfo.text != info) _templeInfo.text = info;
        }

        public void SetBoss(string name, int hp, int max)
        {
            bool on = name != null;
            if (_bossRow.gameObject.activeSelf != on) { _bossRow.gameObject.SetActive(on); _templeInfo.gameObject.SetActive(!on); }
            if (!on) return;
            if (_bossName.text != name) _bossName.text = name;
            UiKit.SetFill(_bossFill, max > 0 ? hp / (float)max : 0f, 1152);
        }

        // ------------------------------------------------------------------ roster
        readonly List<UnityEngine.Object> _faceAssets = new List<UnityEngine.Object>();

        public void SetRoster(IReadOnlyList<UnitInfo> units)
        {
            // the roster is re-sent on every reconnect: free the previous face textures (24-hour operation)
            foreach (var o in _faceAssets) if (o != null) Destroy(o);
            _faceAssets.Clear();
            foreach (var c in _cards) Destroy(c.Root.gameObject);
            _cards.Clear();
            int n = units.Count;
            int cols = n > 26 ? 3 : 2;
            float cw = cols == 3 ? 560 : 840, ch = 100;
            for (int k = 0; k < n && k < 39; k++)
            {
                int col = k / 13, row = k % 13;
                _cards.Add(MakeCard(units[k], col * cw, row * ch, cw, ch, cols == 3));
            }
        }

        Card MakeCard(UnitInfo u, float x, float y, float w, float h, bool compact)
        {
            var c = new Card();
            c.Root = UiKit.Rect(_rosterRoot, "Card_" + u.Id, x, y, w, h);
            c.Bg = UiKit.Img(c.Root, "Bg", 24, 4, w - 32, h - 8, Pal.Card, UiKit.RoundSmall, true);
            var uc = BoardView.UnitColour(u.Slot);
            c.Stripe = UiKit.Img(c.Root, "Stripe", 24, 4, 10, h - 8, uc, UiKit.RoundSmall, true);
            c.Face = UiKit.Img(c.Root, "Face", 44, 6, 88, 88, uc, UiKit.Circle);
            c.Initial = UiKit.Text(c.Face.transform, "Initial", 0, 0, 88, 88, 44, new Color32(18, 20, 30, 255), UiKit.Bold, TextAlignmentOptions.Center);
            c.Initial.text = string.IsNullOrEmpty(u.DisplayName) ? "?" : u.DisplayName.Substring(0, 1);
            float tx = 146;
            float nameW = compact ? 200 : 300;
            c.Name = UiKit.Text(c.Root, "Name", tx, 8, nameW, 48, 40, Pal.Text, UiKit.Bold);
            c.Name.text = u.DisplayName;
            c.Unit = UiKit.Text(c.Root, "Unit", tx, 56, nameW, 36, 28, Pal.TextDim);
            c.Unit.text = u.UnitName;
            float bx = tx + nameW + 12;
            c.HpW = compact ? 180 : 360;
            c.HpBg = UiKit.Img(c.Root, "HpBg", bx, 24, c.HpW, 20, new Color32(8, 10, 16, 255), UiKit.RoundSmall, true);
            c.HpFill = UiKit.Img(c.Root, "HpFill", bx, 24, c.HpW, 20, Pal.Green, UiKit.RoundSmall, true);
            c.Status = UiKit.Text(c.Root, "Status", bx, 52, c.HpW, 40, 28, Pal.Blue);
            float cdx = w - (compact ? 90 : 230);
            c.CdBg = UiKit.Img(c.Root, "CdBg", cdx, 18, 64, 64, new Color32(8, 10, 16, 255), UiKit.RingSprite);
            c.Cd = UiKit.Radial(c.Root, "Cd", cdx, 18, 64, uc);
            if (!compact)
                for (int i = 0; i < 3; i++)
                {
                    c.Items[i] = UiKit.Img(c.Root, "Item" + i, w - 156 + i * 44, 30, 40, 40, Pal.CardHi, UiKit.RoundSmall, true);
                    c.ItemText[i] = UiKit.Text(c.Items[i].transform, "T", 0, 0, 40, 40, 24, Pal.Gold, UiKit.Bold, TextAlignmentOptions.Center);
                    bool has = i < u.Equipped.Count;
                    c.Items[i].gameObject.SetActive(has);
                    if (has) c.ItemText[i].text = string.IsNullOrEmpty(u.Equipped[i].author) ? "?" : u.Equipped[i].author.Substring(0, 1);
                }
            c.Warn = UiKit.Img(c.Root, "Warn", cdx - 56, 26, 48, 48, new Color32(255, 196, 40, 255), UiKit.Circle);
            c.WarnText = UiKit.Text(c.Warn.transform, "T", 0, 0, 48, 48, 34, new Color32(30, 20, 0, 255), UiKit.Bold, TextAlignmentOptions.Center);
            c.WarnText.text = "!";
            c.Warn.gameObject.SetActive(false);
            return c;
        }

        public bool SetFace(int slot, Texture2D tex)
        {
            if (slot < 0 || slot >= _cards.Count || tex == null) return false;
            var c = _cards[slot];
            c.Face.sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f));
            _faceAssets.Add(c.Face.sprite); _faceAssets.Add(tex);
            c.Face.color = Color.white;
            c.Initial.gameObject.SetActive(false);
            return true;
        }

        static string StatusText(StatusMask s)
        {
            if (s == StatusMask.None) return "";
            var sb = new System.Text.StringBuilder();
            if ((s & StatusMask.Stun) != 0) sb.Append("スタン ");
            if ((s & StatusMask.Shield) != 0) sb.Append("シールド ");
            if ((s & StatusMask.Buff) != 0) sb.Append("強化 ");
            if ((s & StatusMask.Hot) != 0) sb.Append("回復中 ");
            if ((s & StatusMask.Slow) != 0) sb.Append("スロー ");
            return sb.ToString().TrimEnd();
        }

        /// <summary>Per-frame update of the dynamic card values. Touches UI only when a value changes.</summary>
        public void UpdateUnits(BoardFrame f)
        {
            for (int k = 0; k < f.UnitCount; k++)
            {
                var u = f.Units[k];
                if (u.Slot >= _cards.Count) continue;
                var c = _cards[u.Slot];
                if (u.Hp != c.LastHp || u.MaxHp != c.LastMax || u.Down != c.LastDown)
                {
                    c.LastHp = u.Hp; c.LastMax = u.MaxHp; c.LastDown = u.Down;
                    float hf = u.MaxHp > 0 ? u.Hp / (float)u.MaxHp : 0f;
                    UiKit.SetFill(c.HpFill, u.Down ? 0f : hf, c.HpW);
                    c.HpFill.color = hf > 0.5f ? Pal.Green : hf > 0.25f ? new Color32(240, 200, 60, 255) : Pal.Red;
                    c.Bg.color = u.Down ? new Color32(30, 30, 36, 255) : (Color)Pal.Card;
                    c.Name.color = u.Down ? Pal.TextDim : Pal.Text;
                    if (u.Down) c.Status.text = "ダウン中";
                    else c.LastStatus = (StatusMask)(-1);
                }
                int q = u.CdTotal > 0 ? Mathf.RoundToInt(64f * (1f - Mathf.Clamp01(u.Cd / (float)u.CdTotal))) : 64;
                if (q != c.LastCdQ)
                {
                    c.LastCdQ = q;
                    c.Cd.fillAmount = q / 64f;
                    c.Cd.color = q >= 64 ? Pal.Gold : (Color)BoardView.UnitColour(u.Slot);
                }
                if (!u.Down && u.Status != c.LastStatus)
                {
                    c.LastStatus = u.Status;
                    c.Status.text = StatusText(u.Status);
                }
                if (u.SkillStopped != c.LastStop) { c.LastStop = u.SkillStopped; c.Warn.gameObject.SetActive(u.SkillStopped); }
            }
        }

        public void ResetCards()
        {
            foreach (var c in _cards)
            {
                c.LastHp = -1; c.LastCdQ = -1; c.LastStop = false; c.Warn.gameObject.SetActive(false);
                UiKit.SetFill(c.HpFill, 1f, c.HpW); c.HpFill.color = Pal.Green; c.Cd.fillAmount = 1f; c.Status.text = "";
                c.Bg.color = Pal.Card; c.Name.color = Pal.Text;
            }
        }

        // ------------------------------------------------------------------ log
        public void Log(string line, Color32 colour)
        {
            if (_logCount == 8)
            {
                for (int k = 1; k < 8; k++) { _logText[k - 1] = _logText[k]; _logCol[k - 1] = _logCol[k]; }
                _logCount = 7;
            }
            _logText[_logCount] = line; _logCol[_logCount] = colour; _logCount++;
            for (int k = 0; k < 8; k++)
            {
                _log[k].text = k < _logCount ? _logText[k] : "";
                _log[k].color = k < _logCount ? _logCol[k] : (Color)Pal.Text;
            }
        }

        public void ClearLog()
        {
            _logCount = 0;
            for (int k = 0; k < 8; k++) _log[k].text = "";
        }

        public IEnumerable<string> LogLines { get { for (int k = 0; k < _logCount; k++) yield return _logText[k]; } }

        // ------------------------------------------------------------------ mode panels
        public void ShowPanel(string title, Color32 titleColour, string body, string foot, Color32 accent)
        {
            _panel.gameObject.SetActive(true);
            _rosterRoot.gameObject.SetActive(false);
            _panelTitle.text = title; _panelTitle.color = titleColour;
            _panelBody.text = body; _panelFoot.text = foot;
            _panelAccent.color = accent;
        }

        public void HidePanel()
        {
            _panel.gameObject.SetActive(false);
            _rosterRoot.gameObject.SetActive(true);
        }

        public bool PanelVisible => _panel.gameObject.activeSelf;
        public string PanelTitle => _panelTitle.text;

        public void ShowVote(JObject d)
        {
            string measure = (string)d["measure"] == "price" ? "値段" : "クールダウン";
            string subject = (string)d["subject"] ?? "";
            int cast = (int?)d["votes_cast"] ?? 0, elig = (int?)d["eligible"] ?? 0;
            int? level = (int?)d["result_level"];
            string body = $"{subject} の{measure}\n\n{(string)d["card_text"] ?? ""}";
            string foot = level.HasValue ? $"結果：レベル {level.Value}（{cast}/{elig}票）" : $"投票中　{cast} / {elig} 票";
            ShowPanel("投票", Pal.Gold, body, foot, Pal.Blue);
            _panelTitle.fontSize = 110;
        }

        public void ShowResult(JObject d, Func<string, string> displayName)
        {
            bool win = (string)d["outcome"] == "win";
            int hp = (int?)d["temple_hp"] ?? 0, gold = (int?)d["gold"] ?? 0;
            string mvp = (string)d["mvp"]?["display_name"] ?? "";
            var sb = new System.Text.StringBuilder();
            sb.Append($"神殿の残り耐久　{hp}\n");
            sb.Append($"全員に {gold} ゴールド\n");
            if (!string.IsNullOrEmpty(mvp)) sb.Append($"MVP　{mvp}\n");
            string next = (string)d["next_stage_id"];
            if ((bool?)d["cleared"] == true) sb.Append("\nすべてのステージをクリアした！");
            else if (!string.IsNullOrEmpty(next)) sb.Append(win ? $"\n次は ステージ {next}" : $"\n明日もう一度 ステージ {next}");
            string foot = (bool?)d["represent_opened"] == true ? "3連敗：再発表のコマが開かれます" : "";
            ShowPanel(win ? "勝利！" : "敗北…", win ? Pal.Gold : new Color32(170, 180, 220, 255), sb.ToString(), foot, win ? Pal.Gold : Pal.Line);
            _panelTitle.fontSize = 150;
        }
    }
}
