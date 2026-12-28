// 마감 점검 while the server is out of reach. Speech recognition and judging live on the server,
// so offline the glasses ask each item themselves and the wearer answers with buttons
// (정상 / 주의 / 위험 / 건너뜀). Every answer is saved on the device at once (a crash or a
// battery swap loses nothing); when the link is back, each saved run goes to the server as one
// "offline_log" with the times it was answered, and is deleted only after the server's reply.
// Each place has its own checklist (its "room": 301호 -> dt_closing, 307호 -> room_307,
// 3층 복도 -> hall3_closing); the one for where you stand is asked. They ship in Resources/Checklists
// (copies of Server/checklists, kept equal by a server test), and the server's newer copy of each,
// sent when you walk in, is kept on the glasses beside them.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace HoloClassroom
{
    public class OfflineChecklist : MonoBehaviour
    {
        /// The checklist when the place is not known (not lined up yet, or a place with none).
        public string checklistId = "dt_closing";

        [Serializable] class ItemDef { public string id, name, ask; }
        [Serializable] class Def { public string id, title, room; public ItemDef[] items; }
        [Serializable] class Saved { public List<OfflineLogReq> runs = new List<OfflineLogReq>(); }

        HoloClient client;
        ActionPresenter presenter;
        Def def;
        Saved saved = new Saved();
        OfflineLogReq current;                  // the run being answered (also in saved.runs)
        int index;
        GameObject popup;
        readonly Dictionary<string, string> sent = new Dictionary<string, string>();   // reqId -> runId
        string FilePath => Path.Combine(Application.persistentDataPath, "offline_checklists.json");

        public bool Running => current != null;
        /// Runs stored on the glasses, not yet acknowledged by the server.
        public int Unsent => saved.runs.Count;

        void Start()
        {
            client = GetComponent<HoloClient>();
            nav = GetComponent<TwinNav>();
            presenter = GetComponent<ActionPresenter>();
            MoveOldCache();
            ReloadDef();
            Load();
            // a run left half done (app closed): it is still sent, as it stands
            foreach (var r in saved.runs) r.reqId = null;
            client.ConnectionChanged += OnConnection;
            client.MessageReceived += OnMessage;
            if (client.Connected) Flush();
        }

        // ------------------------------------------------------------ spots: what is checked where you stand
        TwinNav nav;
        string spotNow = "", roomNow = "", placeLast = "";
        float nextSpot;

        void Update()
        {
            if (nav == null || Time.time < nextSpot) return;
            nextSpot = Time.time + 0.5f;
            string room = nav.PlaceHere();                   // 301호 / 307호 / 3층 복도; null: the last place stays
            if (room != null) placeLast = room;
            // the live dot on the dashboard / Unity floor window
            if (client.Connected && nav.Plan != null && nav.Pose(out var map, out var heading))
                client.Pose(nav.Plan.Name, map, heading, room ?? "");
            string here = nav.SpotHere() ?? "";
            bool newRoom = room != null && room != roomNow;
            if (here == spotNow && !newRoom) return;
            spotNow = here;
            if (newRoom) roomNow = room;
            // a new room: the server switches to its checklist; a spot: it asks what is checked there
            if (client.Connected) client.Near(here, newRoom ? room : "");
        }

        void OnDestroy()
        {
            if (client == null) return;
            client.ConnectionChanged -= OnConnection;
            client.MessageReceived -= OnMessage;
        }

        // ------------------------------------------------------------ link
        void OnConnection(bool up)
        {
            if (up) roomNow = spotNow = "";                // resend where we are to the new session
            if (up) { Flush(); return; }
            if (!Running)
                presenter.Subtitle("서버 연결이 끊겼어요 · 메뉴 > 점검 > [끊김 점검]으로 계속할 수 있어요", UiColors.Amber);
        }

        /// Send every finished run (and any left from an earlier session) that the server has not acknowledged.
        void Flush()
        {
            if (!client.Connected) return;
            foreach (var run in saved.runs)
            {
                if (run == current || sent.ContainsValue(run.runId)) continue;
                if (run.readings == null || run.readings.Length == 0) continue;
                var reqId = client.OfflineLog(run);
                sent[reqId] = run.runId;
            }
        }

        // ------------------------------------------------------------ the checklist itself
        // The server sends its checklist on every connect (edited on the 점검표 등록 web page): it is kept
        // on the glasses and used from then on, also while the link is down. Until one arrives, the copy
        // built into the app.
        static string CachePath(string id) => Path.Combine(Application.persistentDataPath, $"checklist_{id}.json");
        /// <summary>A newer checklist arrived from the server (spots may have moved).</summary>
        public static event Action Updated;

        /// <summary>A checklist's JSON: the server's last copy, else the one built in.</summary>
        public static string LoadText(string id = "dt_closing")
        {
            try { if (File.Exists(CachePath(id))) return File.ReadAllText(CachePath(id)); }
            catch (Exception e) { Debug.LogWarning($"[Offline] {e.Message}"); }
            var asset = Resources.Load<TextAsset>($"Checklists/{id}");
            return asset != null ? asset.text : null;
        }

        /// <summary>The checklist whose "room" is this place (a server copy wins over a built-in one), or null.</summary>
        static string IdFor(string place)
        {
            if (string.IsNullOrEmpty(place)) return null;
            var texts = new List<string>();
            try
            {
                foreach (var f in Directory.GetFiles(Application.persistentDataPath, "checklist_*.json"))
                    texts.Add(File.ReadAllText(f));
            }
            catch (Exception e) { Debug.LogWarning($"[Offline] {e.Message}"); }
            foreach (var a in Resources.LoadAll<TextAsset>("Checklists")) texts.Add(a.text);
            foreach (var t in texts)
            {
                try { var d = JsonUtility.FromJson<Def>(t); if (d != null && d.room == place) return d.id; }
                catch (Exception) { }                           // a broken file: the next one
            }
            return null;
        }

        void ReloadDef()
        {
            var id = IdFor(placeLast) ?? checklistId;
            var text = LoadText(id);
            if (text != null) def = JsonUtility.FromJson<Def>(text);
            else Debug.LogWarning($"[Offline] Resources/Checklists/{id}.json missing");
        }

        /// An older app kept one server copy for every place: file it under its own checklist id.
        static void MoveOldCache()
        {
            var old = Path.Combine(Application.persistentDataPath, "checklist_active.json");
            try
            {
                if (!File.Exists(old)) return;
                var d = JsonUtility.FromJson<Def>(File.ReadAllText(old));
                if (d != null && !string.IsNullOrEmpty(d.id) && !File.Exists(CachePath(d.id))) File.Move(old, CachePath(d.id));
                else File.Delete(old);
            }
            catch (Exception e) { Debug.LogWarning($"[Offline] {e.Message}"); }
        }

        void Keep(string json)
        {
            try
            {
                var d = JsonUtility.FromJson<Def>(json);
                if (d == null || string.IsNullOrEmpty(d.id) || d.items == null || d.items.Length == 0) return;
                var path = CachePath(d.id);
                if (File.Exists(path) && File.ReadAllText(path) == json) return;
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                if (!Running && (def == null || def.id == d.id)) def = d;   // a run in progress keeps its items
                Debug.Log($"[Offline] checklist {d.id}: {d.items.Length} items kept on the glasses");
                Updated?.Invoke();
            }
            catch (Exception e) { Debug.LogWarning($"[Offline] checklist not kept: {e.Message}"); }
        }

        void OnMessage(ServerMessage m)
        {
            if (!string.IsNullOrEmpty(m.checklist)) Keep(m.checklist);
            if (m.reqId == null || !sent.TryGetValue(m.reqId, out var runId)) return;
            sent.Remove(m.reqId);
            if (m.type != "actions") return;                       // error / timeout: kept, sent again next time
            saved.runs.RemoveAll(r => r.runId == runId);
            Save();
            Debug.Log($"[Offline] run {runId} stored on the server");
        }

        // ------------------------------------------------------------ the run
        public void Begin()
        {
            if (Running) { Ask(); return; }                     // bring the question back
            ReloadDef();                                         // the checklist of where you stand now
            if (def == null || def.items == null || def.items.Length == 0)
            {
                presenter.Subtitle("점검표가 기기에 없어요", UiColors.Red);
                return;
            }
            if (client.Connected)
            {
                presenter.Subtitle("서버에 연결돼 있어요: \"홀로야, 마감 점검 시작\"이라고 말하세요", Color.white);
                return;
            }
            current = new OfflineLogReq
            {
                runId = Guid.NewGuid().ToString("N"), checklist = def.id, started = Now(),
                readings = new OfflineReadingDto[0],
            };
            saved.runs.Add(current);
            index = 0;
            Save();
            Ask();
        }

        void Ask()
        {
            if (popup != null) Destroy(popup);
            var it = def.items[index];
            string where = string.IsNullOrEmpty(def.room) ? def.title : $"{def.room} {def.title}";
            string text = $"<size=70%><color=#fd6>연결 끊김 · 기기에 저장</color>  {where}  {index + 1}/{def.items.Length}</size>\n" +
                          $"<b>{it.name}</b>\n<size=80%>{it.ask}</size>";
            popup = presenter.Popup("Offline Checklist", text, 0.42f, new[]
            {
                ("정상", UiColors.Green, (Action)(() => Answer("정상"))),
                ("주의", UiColors.Amber, (Action)(() => Answer("주의"))),
                ("위험", UiColors.Red, (Action)(() => Answer("위험"))),
                ("건너뜀", UiColors.Grey, (Action)(() => Answer("건너뜀"))),
                ("그만", UiColors.Grey, (Action)Stop),
            });
        }

        void Answer(string grade)
        {
            var it = def.items[index];
            var list = new List<OfflineReadingDto>(current.readings)
                { new OfflineReadingDto { item = it.id, grade = grade, ts = Now(), said = $"[버튼] {grade}" } };
            current.readings = list.ToArray();
            Save();
            if (++index < def.items.Length) { Ask(); return; }
            current.finished = Now();
            int bad = list.FindAll(r => r.grade == "주의" || r.grade == "위험").Count;
            End(bad > 0 ? $"점검 끝 · 조치할 것 {bad}개 · 연결되면 서버로 보내요" : "점검 끝 · 이상 없음 · 연결되면 서버로 보내요");
        }

        /// Stop early: what was answered is kept and sent.
        public void Stop()
        {
            if (!Running) return;
            if (current.readings.Length == 0) saved.runs.Remove(current);
            End("점검을 멈췄어요 · 답한 것까지 저장했어요");
        }

        void End(string say)
        {
            if (popup != null) Destroy(popup);
            current = null;
            Save();
            presenter.Subtitle(say, Color.white);
            Flush();
        }

        // ------------------------------------------------------------ storage
        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        void Load()
        {
            try
            {
                if (File.Exists(FilePath)) saved = JsonUtility.FromJson<Saved>(File.ReadAllText(FilePath)) ?? new Saved();
            }
            catch (Exception e) { Debug.LogWarning($"[Offline] could not read {FilePath}: {e.Message}"); }
            if (saved.runs == null) saved.runs = new List<OfflineLogReq>();
            if (saved.runs.Count > 0) Debug.Log($"[Offline] {saved.runs.Count} run(s) waiting to be sent");
        }

        void Save()
        {
            try
            {
                var tmp = FilePath + ".tmp";                     // write then swap: a cut never leaves half a file
                File.WriteAllText(tmp, JsonUtility.ToJson(saved));
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch (Exception e) { Debug.LogWarning($"[Offline] could not save: {e.Message}"); }
        }
    }
}
