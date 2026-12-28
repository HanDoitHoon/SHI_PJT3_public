// The dev console, in the headset: hand-pressable buttons for what glasses mode does by voice,
// so a test on site never depends on speech recognition. Poke with a finger or pinch with the
// hand ray; the palm menu (PalmSummon) brings it in front of you. Temporary: it goes in the
// final build, where everything is spoken.
//
//   pages  길 · 점검 · 재산표 · 말 · 위치, [이전]/[다음]
//   always [확인: 바꾸기]/[취소] while the server asks, [앞으로], [접기]
//
// The buttons send the same phrases you would say, so the server treats them like speech.
// Placement, grab bar and layout: PanelMover. Buttons are rebuilt only when what they say
// changes and never under a finger.
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace HoloClassroom
{
    public class HoloConsole : MonoBehaviour
    {
        public Vector2 offset = new Vector2(0f, -0.02f);   // panel centre, right / up of where you look (m)
        public float listenSec = 8f;

        HoloApp app;
        HoloClient client;
        ActionPresenter presenter;
        VoiceCapture voice;
        TwinNav nav;
        OfflineChecklist offline;
        LiveCamera live;

        PanelMover mover;
        readonly List<Transform> buttons = new List<Transform>();
        string built;
        int page;
        int slotNo = 1;
        float nextText;

        const float Width = 0.28f;
        const float Size = 0.014f;

        struct Btn { public string label; public Color color; public Action click; }
        static readonly Color Teal = UiColors.Teal, Blue = UiColors.Blue, Grey = UiColors.Grey,
                              Amber = UiColors.Amber, Red = UiColors.Red, Green = UiColors.Green;

        static readonly string[] Pages = { "길", "점검", "재산표", "말", "위치" };

        void Start()
        {
            app = GetComponent<HoloApp>();
            client = GetComponent<HoloClient>();
            presenter = GetComponent<ActionPresenter>();
            voice = GetComponent<VoiceCapture>();
            nav = GetComponent<TwinNav>();
            offline = GetComponent<OfflineChecklist>();
            live = GetComponent<LiveCamera>();
            mover = PanelMover.Create(transform, "Holo Console", presenter, Width - 0.02f, Size, offset);
        }

        /// Back in front of you (palm up, see PalmSummon).
        public void Summon()
        {
            nextText = 0f;
            if (mover != null) mover.Summon();
        }

        /// Spoken panel controls (server "command" actions): the same as pressing these buttons.
        public bool Run(string cmd, string arg)
        {
            if (mover == null) return false;
            switch (cmd)
            {
                case "panel_show": mover.Summon(); return true;
                case "panel_hide": mover.Hide(); return true;
                case "bigger": mover.ScaleBy(1.2f); return true;
                case "smaller": mover.ScaleBy(1f / 1.2f); return true;
                case "tab":
                    int i = Array.IndexOf(Pages, arg);
                    if (i >= 0) { page = i; mover.Summon(); }
                    return true;
            }
            return false;
        }

        /// The server switches what it hears and says (and answers with the `lang` command); without it, the
        /// next hello tells it.
        void SwitchLang()
        {
            bool en = !Lang.English;
            Lang.Set(en ? "en" : "ko");
            if (client.Connected) Say(en ? "영어로 바꿔" : "한국어로 바꿔");
        }

        void Say(string t) => client.Utterance(t, null, HoloApp.UserPos());
        string Slot(int n) => $"{client.room}-PC-{n:000}";

        // ------------------------------------------------------------ what is on the panel
        string Body()
        {
            var b = new StringBuilder();
            // full size and light colours only: small or grey text does not survive the headset
            // (dim = see-through) and Remoting's video compression
            b.Append("<b>").Append(Pages[page]).Append("</b>  <size=85%><color=#ccc>")
             .Append(page + 1).Append('/').Append(Pages.Length).Append("</color></size>\n<size=100%>");
            b.Append(client.Connected ? $"서버 연결됨 {client.RttMs:0} ms" + (client.PendingCount > 0 ? $" · 대기 {client.PendingCount}" : "")
                                      : "<color=#f88>서버 연결 중…</color>").Append('\n');
            switch (Pages[page])
            {
                case "길":
                    if (nav != null)
                    {
                        b.Append(nav.Note).Append('\n');
                        if (nav.Here(out var p)) b.Append($"도면 위 내 위치 ({p.x:0}, {p.y:0}) px\n");
                        else if (nav.Plan != null) b.Append("원점: ").Append(nav.Plan.StartNote).Append('\n');
                    }
                    break;
                case "점검":
                    b.Append("말로 해도 같아요: \"마감 점검 시작\", \"남은 거 뭐야\"\n");
                    if (live != null) b.Append("실시간 점검: ").Append(live.Note).Append('\n');
                    if (!client.Connected) b.Append("<color=#fd6>서버 끊김: [끊김 점검]은 버튼으로 하고 기기에 저장돼요</color>\n");
                    if (offline != null && offline.Unsent > 0) b.Append($"서버로 안 보낸 점검 {offline.Unsent}건 (연결되면 보내요)\n");
                    break;
                case "재산표":
                    if (nav != null && nav.LookedPc != null) b.Append($"보고 있는 모니터 {nav.LookedPc}\n");
                    b.Append($"PC 번호 {Slot(slotNo)}\n");
                    break;
                case "말":
                    if (voice != null)
                    {
                        b.Append($"마이크 {voice.Current} · 레벨 {voice.Level:0.000}" +
                                 (!voice.handsFree && voice.ListenRemaining > 0 ? $" · <color=#5d5>듣는 중 {voice.ListenRemaining:0}s</color>" : "")).Append('\n');
                        b.Append(voice.handsFree ? "<color=#5d5>항상 듣기</color>: \"홀로야, …\" 로 시작해서 말하세요\n"
                                                 : "듣기 버튼을 누른 뒤 말하세요\n");
                    }
                    else b.Append("마이크 없음: 문장 버튼만\n");
                    break;
                case "위치":
                    b.Append("위 막대를 잡고 끌면 옮겨져요\n");
                    b.Append("못 찾으면 손바닥을 펴면 가운데 뜨는 [메뉴]\n");
                    b.Append(mover.follow ? "멀리 걸어가면 따라와요 (2.5 m)" : "그 자리에 있어요 (안 따라옴)").Append('\n');
                    break;
            }
            if (presenter.PendingConfirmId != null) b.Append("<color=#fd6>서버가 묻는 중: 확인/취소</color>\n");
            return b.Append("</size>").ToString().TrimEnd('\n');
        }

        List<Btn> Buttons()
        {
            var l = new List<Btn>();
            void Add(string label, Color c, Action a) => l.Add(new Btn { label = label, color = c, click = a });

            if (presenter.PendingConfirmId != null)
            {
                Add("확인: 바꾸기", Green, () => presenter.Reply(true));
                Add("취소", Red, () => presenter.Reply(false));
            }
            switch (Pages[page])
            {
                case "길":
                    if (nav == null) break;
                    if (!nav.Scanning) Add("301호에서 위치 찾기", Teal, nav.Locate);
                    Add("원점에서 맞추기", Grey, nav.AlignOrigin);
                    if (nav.Aligned)
                    {
                        Add("②에서 방향 맞추기", Blue, nav.AlignMark2);
                        Add("여기가 앞문", Amber, () => nav.SetDoor("앞문"));   // stand at 301호's front door, press
                        Add("여기가 뒷문", Amber, () => nav.SetDoor("뒷문"));
                        Add("비상구", Red, () => nav.Go("비상구"));
                        Add("301호", Teal, () => nav.Go("301호"));
                        Add("307호", Teal, () => nav.Go("307호"));
                        Add("303호", Teal, () => nav.Go("303호"));
                        Add("306호", Teal, () => nav.Go("306호"));
                        Add("안내 끄기", Grey, nav.Stop);
                    }
                    break;
                case "점검":
                    if (offline != null && !client.Connected)
                        Add(offline.Running ? "끊김 점검 계속" : "끊김 점검", Amber, offline.Begin);
                    if (live != null) Add(live.On ? "실시간 점검 끄기" : "실시간 점검 켜기", Amber, () => live.On = !live.On);
                    Add("마감 점검 시작", Teal, () => Say("마감 점검 시작"));
                    Add("남은 거", Blue, () => Say("남은 거 뭐야"));
                    Add("건너뛰기", Grey, () => Say("건너뛰어"));
                    Add("점검 끝", Amber, () => Say("점검 끝"));
                    Add("오늘 바뀐 거", Grey, () => Say("오늘 바뀐 거 정리해줘"));
                    break;
                case "재산표":
                    Add("−", Grey, () => slotNo = Mathf.Max(1, slotNo - 1));
                    Add("+", Grey, () => slotNo = Mathf.Min(999, slotNo + 1));
                    if (app != null && nav != null && nav.LookedPc != null)
                    {
                        var looked = nav.LookedPc;
                        string pcLabel = int.TryParse(looked.Substring(looked.LastIndexOf('-') + 1), out int n) ? $"{n}번" : looked;
                        Add($"보는 PC({pcLabel}) 재산표 읽기", Amber, () => app.ReadTag(looked));
                    }
                    if (app != null) Add($"{slotNo}번 재산표 읽기", Amber, () => app.ReadTag(Slot(slotNo)));
                    break;
                case "말":
                    if (voice != null)
                    {
                        Add(voice.handsFree ? "항상 듣기 끄기" : "항상 듣기 켜기", Teal, () => voice.handsFree = !voice.handsFree);
                        // the server takes speech without "홀로야" for a few seconds after this
                        if (!voice.handsFree) Add($"듣기 {listenSec:0}초", Teal, () => { Say("홀로야"); voice.Listen(listenSec); });
                        if (Microphone.devices.Length > 1) Add("마이크 바꾸기", Grey, NextMic);
                        // why the mic is off, when it is (권한 거부 / 입력 실패 / 윈도우 48kHz)
                        Add($"마이크: {voice.MicInfo}", Grey, () => { });
                    }
                    Add(Lang.English ? "한국어" : "English", Blue, SwitchLang);
                    Add("네, 바꿔줘", Green, () => Say("네, 바꿔줘"));
                    Add("아니, 그대로", Red, () => Say("아니, 그대로 둬"));
                    break;
                case "위치":
                    Add(mover.follow ? "따라옴 끄기" : "따라옴 켜기", Teal, () => mover.follow = !mover.follow);
                    Add("크게", Grey, () => mover.ScaleBy(1.2f));
                    Add("작게", Grey, () => mover.ScaleBy(1f / 1.2f));
                    break;
            }
            // footer: pages, bring back, fold
            Add("이전", Grey, () => page = (page + Pages.Length - 1) % Pages.Length);
            Add("다음", Grey, () => page = (page + 1) % Pages.Length);
            Add("앞으로", Blue, mover.Summon);
            Add("접기", Grey, () => mover.Hide());
            return l;
        }

        void NextMic()
        {
            var devs = Microphone.devices;
            int i = Array.IndexOf(devs, voice.device);
            voice.StartMic(devs[(i + 1) % devs.Length]);
        }

        // ------------------------------------------------------------ layout
        void Refresh()
        {
            var want = Buttons();
            var sig = new StringBuilder();
            foreach (var x in want) sig.Append(x.label).Append('|');
            // never swap buttons under a finger or a ray: wait until the hand moves off
            if (sig.ToString() != built && !mover.InUse)
            {
                built = sig.ToString();
                foreach (var t in buttons) Destroy(t.gameObject);
                buttons.Clear();
                foreach (var x in want)
                {
                    var click = x.click;
                    buttons.Add(presenter.Button(mover.transform, x.label, x.color, Vector3.zero, () => { click(); nextText = 0f; }).transform);
                }
            }
            mover.Layout(Body(), buttons, Width);
        }

        void LateUpdate()
        {
            if (mover == null) return;
            if (Time.unscaledTime >= nextText)
            {
                nextText = Time.unscaledTime + 0.25f;
                Refresh();
            }
        }
    }
}
