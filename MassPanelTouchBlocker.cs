using System.Collections.Generic;
using SFS.Input;
using UnityEngine;

namespace ReMass
{
    // A hit-testing shim registered with SFS's own touch system (TouchElements). SFS routes all
    // build-scene input through TouchElements.RaycastElements, which only considers registered
    // I_Touchable elements — native Unity UI is invisible to it, which is why clicks on our
    // window fell straight through to the world (selecting / moving parts). By registering this
    // element, covering the panel's screen rect and swallowing the gesture, SFS treats the panel
    // like one of its own UI elements and stops routing the click to the build grid.
    //
    // (Harmony-based input blocking does NOT work here: on Apple Silicon the Mono runtime fails
    // to compile any Harmony patch — every patch attempt logs "IL Compile Error".)
    public class MassPanelTouchBlocker : MonoBehaviour, I_Touchable
    {
        public RectTransform panel;

        void OnEnable()
        {
            TouchElements.AddElement(this);
        }

        void OnDisable()
        {
            TouchElements.RemoveElement(this);
        }

        public List<int> GetPriority()
        {
            // Same priority scheme SFS's own UI buttons use, so we sort above the world.
            return TouchElements.GetPriority(transform);
        }

        public bool PointcastElement(TouchPosition position)
        {
            if (panel == null || !panel.gameObject.activeInHierarchy)
                return false;

            // The panel rect shrinks to just the header when collapsed, so this automatically
            // only blocks the visible area.
            return RectTransformUtility.RectangleContainsScreenPoint(panel, position.pixel, null);
        }

        // Swallow every gesture that lands on the panel so nothing reaches the world.
        public void OnInputStart(OnInputStartData data) { }
        public void OnInputStay(OnInputStayData data) { }
        public void OnInputEnd(OnInputEndData data) { }
        public void OnTouchLongClick(OnTouchLongClickData data) { }
        public void OnNotStationary(OnNotStationary data) { }
        public void OnDrag(DragData data) { }
        public void OnZoom(ZoomData data) { }
        public void OnMouseEnter() { }
        public void OnMouseExit() { }
    }
}
