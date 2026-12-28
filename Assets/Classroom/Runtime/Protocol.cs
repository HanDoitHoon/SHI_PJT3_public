// Wire format shared with Server/server/protocol.py.
// JsonUtility has no polymorphism, so every server action arrives as one flat
// ActionDto; "kind" says which fields are meaningful.
using System;
using UnityEngine;

namespace HoloClassroom
{
    [Serializable]
    public class Vec3
    {
        public float x, y, z;
        public Vec3() { }
        public Vec3(Vector3 v) { x = v.x; y = v.y; z = v.z; }
    }

    // ------------------------------------------------------------- client -> server
    [Serializable] class HelloReq { public string type = "hello"; public string reqId; public string device = "hololens2"; public string room; public string lang; }
    [Serializable] class PingReq { public string type = "ping"; public float t; }
    [Serializable] class TouchReq { public string type = "touch"; public string reqId; public string objectId; public Vec3 userPos; }
    [Serializable] class PhotoReq { public string type = "photo"; public string reqId; public string objectId; public string image; public string decoded; public string mode; }
    [Serializable] class UtteranceReq { public string type = "utterance"; public string reqId; public string text; public string gazeId; public Vec3 userPos; }
    [Serializable] class AudioStartReq { public string type = "audio_start"; public string reqId; public int sampleRate; public string gazeId; public Vec3 userPos;
                                         public bool serverEnd = true; }   // the server says where the sentence ends (audio_stop)
    [Serializable] class AudioEndReq { public string type = "audio_end"; public string reqId; public bool cancel; }
    // pos = box centre (room-local), rotY = yaw relative to the room, scale = the slot box's local scale
    // a 마감 점검 run answered on the glasses while the server was unreachable (OfflineChecklist)
    [Serializable] class OfflineReadingDto { public string item; public string grade; public double ts; public string said; }
    [Serializable] class OfflineLogReq { public string type = "offline_log"; public string reqId; public string runId; public string checklist;
                                         public double started; public double finished; public OfflineReadingDto[] readings; }
    // walked into a checklist spot ("교탁"; "" = left it): the server asks what is checked there
    [Serializable] class PoseReq { public string type = "pose"; public string floor; public float x; public float y; public float heading; public string room; }
    [Serializable] class NearReq { public string type = "near"; public string reqId; public string spot; public string room; }
    [Serializable] class ConfirmReplyReq { public string type = "confirm_reply"; public string reqId; public string confirmId; public bool accept; }

    // ------------------------------------------------------------- server -> client
    [Serializable]
    public class ActionDto
    {
        public string kind;          // status|highlight|card|ghost|arrow|confirm|move|say
        public string objectId;      // status, highlight, card (empty = HUD)
        public string state;         // status: ok|check_needed|misplaced
        public string color;         // highlight: teal|amber|red|green
        public string title;         // card
        public string[] lines;       // card
        public string assetId;       // ghost, move
        public string at;            // ghost: slot
        public string to;            // arrow: slot
        public Vec3[] path;          // arrow: room-local floor points
        public string confirmId;     // confirm
        public string question;      // confirm
        public string toSlot;        // move
        public string text;          // say
        public Vec3 pos;             // fit: slot box centre, room-local
        public float rotY;           // fit: yaw relative to the room
        public Vec3 scale;           // fit: slot box local scale
        public string cmd;           // command: what the glasses do (read_tag, capture, tab, …)
        public string arg;           // command: its slot / page
    }

    [Serializable]
    public class ServerMessage
    {
        public string type;          // actions|error|pong|audio_stop
        public string reqId;
        public string source;        // fastpath|agent|system
        public float ms;
        public ActionDto[] actions;
        public bool cancel;          // audio_stop: only noise, no answer follows
        public string code;          // error
        public string message;       // error
        public float t;              // pong
        public string transcript;    // what STT heard (audio requests)
        public string checklist;     // hello reply: the checklist file (JSON) the glasses keep (OfflineChecklist)
        public float sttMs;
        public string seen;          // what the asset-tag reader read (photo requests)
    }
}
