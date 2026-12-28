// Draws the edge of a grab area (its BoxCollider's front face) while a hand ray or a hand is
// on it, so you can see what you are about to move and how big the area is.
using MixedReality.Toolkit.SpatialManipulation;
using UnityEngine;

namespace HoloClassroom
{
    [RequireComponent(typeof(BoxCollider))]
    public class GrabOutline : MonoBehaviour
    {
        public float width = 0.003f;
        Material hoverMat, heldMat;     // white while pointed at, green while held

        ObjectManipulator manip;
        BoxCollider box;
        LineRenderer line;

        public static GrabOutline On(GameObject go, ActionPresenter p)
        {
            var o = go.GetComponent<GrabOutline>();
            if (o == null) o = go.AddComponent<GrabOutline>();
            o.hoverMat = p.Tint(Color.white, 0.6f);
            o.heldMat = p.Tint(new Color(0.24f, 0.86f, 0.52f), 0.95f);
            o.Build();
            return o;
        }

        void Build()
        {
            manip = GetComponent<ObjectManipulator>();
            box = GetComponent<BoxCollider>();
            if (line != null) return;
            var go = new GameObject("Grab Outline");
            go.transform.SetParent(transform, false);
            line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = false;
            line.loop = true;
            line.positionCount = 4;
            line.numCornerVertices = 2;
            line.sharedMaterial = hoverMat;
            line.enabled = false;
        }

        void LateUpdate()
        {
            if (line == null || manip == null) return;
            bool on = box.enabled && (manip.isHovered || manip.isSelected);
            line.enabled = on;
            if (!on) return;
            Vector3 c = box.center, e = box.size * 0.5f;
            float z = c.z - e.z;                        // the face toward the user
            line.SetPosition(0, new Vector3(c.x - e.x, c.y + e.y, z));
            line.SetPosition(1, new Vector3(c.x + e.x, c.y + e.y, z));
            line.SetPosition(2, new Vector3(c.x + e.x, c.y - e.y, z));
            line.SetPosition(3, new Vector3(c.x - e.x, c.y - e.y, z));
            // a constant width on screen whatever the parent scale
            line.widthMultiplier = width;
            line.sharedMaterial = manip.isSelected ? heldMat : hoverMat;
        }
    }
}
