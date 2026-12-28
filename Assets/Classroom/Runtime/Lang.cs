// 한국어 / English. The code keeps writing Korean; text goes through Lang.T where it is drawn
// (subtitle, status line, panel, button, console), which puts it into English when that is on.
// The server does the same with what it sends (Server/server/english.py), so a reply arrives in
// English and passes through here unchanged.
//
// Names the app works with (rooms for TwinNav.Go, spots, grades) are never translated, only what
// is drawn. A text the table does not know stays Korean.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;

namespace HoloClassroom
{
    public static class Lang
    {
        const string Key = "holo.lang";
        static bool? english;

        /// Kept on the glasses: the next start (and the next link to the server, see HelloReq) is the same.
        public static bool English => english ??= PlayerPrefs.GetString(Key, "ko") == "en";
        public static string Code => English ? "en" : "ko";
        public static event Action Changed;

        public static void Set(string code)
        {
            bool en = code == "en";
            if (en == English) return;
            english = en;
            PlayerPrefs.SetString(Key, en ? "en" : "ko");
            PlayerPrefs.Save();
            Changed?.Invoke();
        }

        /// The text as it is drawn now.
        public static string T(string ko) => English ? ToEnglish(ko) : ko;

        static readonly Dictionary<string, string> cache = new Dictionary<string, string>();

        public static string ToEnglish(string ko)
        {
            if (string.IsNullOrEmpty(ko) || !Hangul.IsMatch(ko)) return ko;
            if (cache.TryGetValue(ko, out var en)) return en;
            en = ko;
            foreach (var (pat, rep) in Sentences) en = pat.Replace(en, rep);
            if (Hangul.IsMatch(en))
                foreach (var (word, rep) in Words) en = en.Replace(word, rep);
            en = Room.Replace(en, "Room $1");
            en = Floor.Replace(en, "floor $1");
            if (cache.Count > 300) cache.Clear();           // texts with a running number in them
            return cache[ko] = en;
        }

        static readonly Regex Hangul = new Regex("[가-힣]"), Room = new Regex(@"(\d{3})호"), Floor = new Regex(@"(\d)층");

        static (Regex, string) S(string pattern, string english) => (new Regex(pattern), english);

        // whole sentences, in order; $1 = the part that changes
        static readonly (Regex, string)[] Sentences =
        {
            // the way
            S(@"(\S[^\n]*?)은\(는\) (\S+?)이에요 · 먼저 (.+?)까지 (\d+) m, 화살표를 따라가세요", "$1 is on $2 · first $4 m to the $3, follow the arrows"),
            S(@"먼저 (.+?)까지 (\d+) m, 화살표를 따라가세요", "First $2 m to the $1, follow the arrows"),
            S(@"(\S[^\n]*?)까지 (\d+) m, 초록 화살표를 따라가세요", "$1: $2 m, follow the green arrows"),
            S(@"계단으로 (.+?)까지 올라가세요", "Take the stairs up to $1"),
            S(@"계단으로 (.+?)까지 내려가세요", "Take the stairs down to $1"),
            S(@"(\S[^\n]*?)에 도착했어요", "You have arrived: $1"),
            S(@"^지금 (.+?)이에요$", "You are on $1 now"),
            S(@"^(\d층)이에요$", "You are on $1"),
            S(@"'(.+?)'은\(는\) 도면에 없어요", "'$1' is not on the map"),
            S("이미 복도에 있어요", "You are already in the corridor"),
            // lining up
            S(@"원점에 서서 \[원점에서 맞추기\]를 먼저 눌러 주세요", "Stand at the start point and press [Align at start] first"),
            S(@"원점에 서서 \[원점에서 맞추기\]", "Stand at the start point: [Align at start]"),
            S(@"공간 메쉬 없음: 원점에서 \[원점에서 맞추기\]", "No room mesh: use [Align at start] at the start point"),
            S(@"301호 모델 없음: 원점에서 \[원점에서 맞추기\]", "No model of Room 301: use [Align at start] at the start point"),
            S("위치: 지난번 맞춘 301호 기준", "Position: as last aligned in Room 301"),
            S("지난번 위치로 맞췄어요", "Aligned as last time"),
            S(@"301호에서 벽과 책상을 천천히 둘러보세요 \(스캔 (.+?)\)", "Look slowly around the walls and desks of Room 301 (scan $1)"),
            S(@"위치: 301호 스캔으로 맞춤 \(점수 (.+?)\)", "Position: aligned by scanning Room 301 (score $1)"),
            S("301호를 찾았어요. 이제 어디서든 길 안내가 돼요", "Found Room 301. Guidance works from anywhere now"),
            S(@"원점 맞춤 √ · ②\((.+?)\)에서 \[②에서 방향 맞추기\]", "Start point √ · at ② press [Set direction at ②]"),
            S("원점 · ② 맞춤 √", "Start point · ② √"),
            S("원점에 맞췄어요", "Aligned at the start point"),
            S("원점에서 먼저 맞춰 주세요", "Align at the start point first"),
            S("②가 원점에서 너무 가까워요", "② is too close to the start point"),
            S("방향을 맞췄어요", "Direction set"),
            S("위치: QR로 맞춤", "Position: aligned by QR"),
            S(@"QR\((.+?)\)로 위치를 맞췄어요", "Aligned by QR ($1)"),
            S("QR로 위치 보정: (.+)", "Position corrected by QR: $1"),
            S("위치 QR로 먼저 방 위치를 맞춰 주세요", "Look at a position QR first to align the room"),
            S("재산표는 읽었는데 어느 자리 PC인지 모르겠어요", "I read the asset tag, but I can't tell which seat it is"),
            S("아직 스캔이 부족해요", "Not enough scanned yet"),
            S("바닥이 아직 안 보여요", "The floor is not visible yet"),
            S("벽이 아직 안 보여요", "The walls are not visible yet"),
            S("스캔 범위가 너무 넓어요", "The scanned area is too large"),
            S(@"(\S+) 도면 없음", "No plan for $1"),
            S(@"도면 위 내 위치 \(", "Me on the plan ("),
            S(@"원점: [^\n]*", "Start point: see the plan"),
            // asking
            S("모니터를 바라보고 다시 말해 주세요", "Look at the monitor and say it again"),
            S("몇 번 자리인지 먼저 말해 주세요", "Say the seat number first"),
            S("\"네\" 또는 \"바꿔줘\"라고 말해도 돼요", "You can also say \"yes\""),
            S(" · \"홀로야\"로 시작하면 들어요", " · start with \"Hey Holo\""),
            // link
            S(@"서버 연결됨 (\d+ ms)", "Connected $1"),
            S("서버 연결 중…", "Connecting to the server…"),
            S("서버에 연결되지 않았어요", "Not connected to the server"),
            S(@"서버 연결이 끊겼어요 · 메뉴 > 점검 > \[끊김 점검\]으로 계속할 수 있어요", "Connection lost · go on with Menu > Check > [Offline check]"),
            S("연결이 끊겼어요", "Connection lost"),
            S("응답이 너무 늦어요", "The answer took too long"),
            S(" · 대기 (\\d+)", " · waiting $1"),
            S("<color=#5d5>듣고 있어요</color>", "<color=#5d5>Listening</color>"),
            // offline checklist
            S("연결 끊김 · 기기에 저장", "Offline · saved on the glasses"),
            S("점검표가 기기에 없어요", "No checklist on the glasses"),
            S("서버에 연결돼 있어요: \"홀로야, 마감 점검 시작\"이라고 말하세요", "You are connected: say \"Hey Holo, start the checklist\""),
            S(@"점검 끝 · 조치할 것 (\d+)개 · 연결되면 서버로 보내요", "Check finished · $1 need action · sent when the link is back"),
            S("점검 끝 · 이상 없음 · 연결되면 서버로 보내요", "Check finished · no problem · sent when the link is back"),
            S("점검을 멈췄어요 · 답한 것까지 저장했어요", "Check stopped · your answers so far are saved"),
            S("PC와 모니터가 다 꺼졌는지 말해 주세요", "Are all PCs and monitors off?"),
            S("실내등이 다 꺼졌는지 말해 주세요", "Are all the lights off?"),
            S("출입문을 잠갔는지 말해 주세요", "Is the door locked?"),
            S("창문이 다 닫히고 잠겼는지 말해 주세요", "Are all windows closed and locked?"),
            // console pages
            S("말로 해도 같아요: \"마감 점검 시작\", \"남은 거 뭐야\"", "Or say: \"start the checklist\", \"what's left\""),
            S(@"서버 끊김: \[끊김 점검\]은 버튼으로 하고 기기에 저장돼요", "Offline: [Offline check] works by buttons and is saved here"),
            S(@"서버로 안 보낸 점검 (\d+)건 \(연결되면 보내요\)", "$1 checks not sent yet (sent when connected)"),
            S("보고 있는 모니터 ", "Looking at "),
            S("PC 번호 ", "PC "),
            S("<color=#5d5>듣는 중 ", "<color=#5d5>listening "),
            S("<color=#5d5>항상 듣기</color>: \"홀로야, …\" 로 시작해서 말하세요", "<color=#5d5>Hands-free</color>: start with \"Hey Holo, …\""),
            S("듣기 버튼을 누른 뒤 말하세요", "Press Listen, then speak"),
            S("마이크 없음: 문장 버튼만", "No microphone: sentence buttons only"),
            S(@"마이크 (\w+) · 레벨 ", "Mic $1 · level "),
            S("위 막대를 잡고 끌면 옮겨져요", "Grab the bar on top to move this panel"),
            S(@"못 찾으면 손바닥을 펴면 가운데 뜨는 \[메뉴\]", "Lost it? Open your palm: [Menu]"),
            S(@"멀리 걸어가면 따라와요 \(2\.5 m\)", "Follows you when you walk away (2.5 m)"),
            S(@"그 자리에 있어요 \(안 따라옴\)", "Stays where it is"),
            S("서버가 묻는 중: 확인/취소", "The server asks: confirm or cancel"),
            // buttons
            S(@"^보는 PC\((\d+)번\) 재산표 읽기$", "Read tag of this PC ($1)"),
            S(@"^보는 PC\((.+?)\) 재산표 읽기$", "Read tag of this PC ($1)"),
            S(@"^(\d+)번 재산표 읽기$", "Read tag of PC $1"),
            S(@"^듣기 (\d+)초$", "Listen $1 s"),
            S("^마이크: ", "Mic: "),
            S(@"윈도우 (\d+kHz)", "Windows $1"),
        };

        // what is left: labels and names, longer ones first
        static readonly (string, string)[] Words =
        {
            ("301호에서 위치 찾기", "Find me in Room 301"), ("②에서 방향 맞추기", "Set direction at ②"), ("원점에서 맞추기", "Align at start"),
            ("휴게실 · 강사대기실", "lounge"), ("끊김 점검 계속", "Go on offline"), ("마감 점검 시작", "Start checklist"),
            ("항상 듣기 끄기", "Hands-free off"), ("항상 듣기 켜기", "Hands-free on"), ("확인: 바꾸기", "Confirm: move"),
            ("아니, 그대로", "No, keep it"), ("≡ 잡고 옮기기 ≡", "≡ grab to move ≡"), ("마이크 바꾸기", "Change mic"),
            ("오늘 바뀐 거", "Changed today"), ("따라옴 끄기", "Follow off"), ("따라옴 켜기", "Follow on"), ("네, 바꿔줘", "Yes, move it"),
            ("안내 끄기", "Stop guidance"), ("끊김 점검", "Offline check"), ("알아듣는 중…", "Working it out…"),
            ("듣고 있어요", "Listening"), ("말하는 중", "Speaking"), ("듣는 중", "Listening"), ("장치 없음 (권한?)", "no device (permission?)"),
            ("PC·모니터", "PCs and monitors"), ("건너뛰기", "Skip"), ("점검 끝", "Finish"), ("장치 없음", "no device"), ("남은 거", "What's left"),
            ("바꾸기", "Move"), ("재산표", "Asset tag"), ("비상구", "emergency exit"), ("화장실", "restroom"), ("계단실", "stairs"),
            ("엘리베이터", "elevator"), ("대강의장", "auditorium"), ("실내등", "Room lights"), ("출입문", "Door"), ("건너뜀", "Skip"),
            ("앞문 옆", "front door"), ("뒷문 옆", "back door"), ("앞으로", "To front"), ("이전", "Back"), ("다음", "Next"), ("접기", "Hide"),
            ("메뉴", "Menu"), ("취소", "Cancel"), ("정상", "OK"), ("주의", "Caution"), ("위험", "Danger"), ("그만", "Stop"), ("점검", "Check"),
            ("위치", "Panel"), ("크게", "Bigger"), ("작게", "Smaller"), ("복도", "corridor"), ("계단", "stairs"), ("로비", "lobby"),
            ("창문", "Windows"), ("북쪽 ", "north "), ("남쪽 ", "south "), ("(남)", "(men)"), ("(여)", "(women)"),
            ("<b>길</b>", "<b>Way</b>"), ("<b>말</b>", "<b>Voice</b>"),
        };
    }

    /// A label drawn once and left there (a button, the grab bar): drawn again when the language changes.
    public class LangLabel : MonoBehaviour
    {
        string korean, format;

        public static void On(TextMeshPro text, string korean, string format = "<b>{0}</b>")
        {
            var l = text.gameObject.AddComponent<LangLabel>();
            l.korean = korean;
            l.format = format;
            l.Draw();
        }

        void Awake() => Lang.Changed += Draw;
        void OnDestroy() => Lang.Changed -= Draw;
        void Draw() { if (korean != null) GetComponent<TextMeshPro>().text = string.Format(format, Lang.T(korean)); }
    }
}
