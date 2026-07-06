using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ModLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ReMass
{
    public class AbsoluteMassWindow : MonoBehaviour
    {
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        static AbsoluteMassWindow instance;

        static float blockInputUntil;

        static readonly Color CardColor = new Color(0.08f, 0.08f, 0.08f, 0.94f);
        static readonly Color HeaderColor = new Color(0.15f, 0.15f, 0.15f, 0.98f);
        static readonly Color ButtonColor = new Color(0.20f, 0.22f, 0.25f, 0.98f);
        // Data key from the original blueprint format — kept as-is so we can still recognise and
        // clean up leftover fields in old saves. Not user-visible; do NOT rename with the mod.
        const string LegacySavedMassKey = "__AbsoluteMassMod_mass";
        const string BlueprintAddressKey = "pid";
        const string LegacyBlueprintAddressKey = "amm_id";
        const string BadBlueprintAddressKey = "pid_id";
        const string BlueprintAddressPrefix = "pid_";
        const string LegacyBlueprintAddressPrefix = "amm_";
        // The "owner" tag stored in every mass record (PartId pid-records.tsv). It's the key that
        // links saved masses to this mod. Renaming it would orphan every mass the user already
        // set, so it stays "AbsoluteMassMod" forever even though the mod is now called ReMass.
        const string MassRecordOwner = "AbsoluteMassMod";
        const string MassRecordKey = "mass";

        bool visible = true;
        bool collapsed;
        string massInput = "1";
        string status = "";
        object selectedPart;
        int lastAutoReadPartId = int.MinValue;
        bool editingInput;
        double lastMass;
        float nextSavedMassScan;
        float forcedRestoreUntil;
        float nextForcedRestore;
        float nextRuntimePartWatch;
        int lastRuntimePartSignature = int.MinValue;
        GameObject uiRoot;
        RectTransform cardRect;
        RectTransform bodyRect;
        Text targetText;
        Text statusText;
        Text collapseButtonText;
        InputField massField;
        static readonly Hashtable editedMassByPartId = new Hashtable();
        static readonly Hashtable restoredMassByPartId = new Hashtable();
        static readonly Hashtable sidecarMassByKey = new Hashtable();
        static readonly Hashtable sidecarAddressByPartKey = new Hashtable();
        static readonly Hashtable sidecarPartKeyByAddress = new Hashtable();
        static readonly Hashtable legacyMassByPartKey = new Hashtable();
        static readonly Hashtable blueprintAddressByPartKey = new Hashtable();
        static readonly Hashtable blueprintAddressByPartIndex = new Hashtable();
        static readonly Hashtable blueprintPartKeyByPartIndex = new Hashtable();
        static bool sidecarLoaded;
        static string blueprintAddressPath;
        static DateTime blueprintAddressWriteTimeUtc;
        float nextBlueprintAddressScan;

        public static bool ShouldBlockGameInput
        {
            get
            {
                if (instance == null || !instance.visible)
                    return false;

                if (Time.realtimeSinceStartup < blockInputUntil)
                    return true;

                return instance.PointerOverCard();
            }
        }

        public static void Ensure()
        {
            if (instance != null)
                return;

            var host = new GameObject("AbsoluteMassMod_Window");
            DontDestroyOnLoad(host);
            instance = host.AddComponent<AbsoluteMassWindow>();
        }

        public static void ScheduleRestoreBurst(string reason)
        {
            if (instance != null)
                instance.ScheduleForcedRestore(reason);
        }

        void Awake()
        {
            PartIdBridge.Ensure();
            EnsureRecordFileExists();
            BuildCardUi();
            RefreshUiText();
            ScheduleForcedRestore("mod loaded");

            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnActiveSceneChanged;
        }

        void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnActiveSceneChanged;

            if (instance == this)
                instance = null;
        }

        void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            ScheduleForcedRestore("scene loaded: " + scene.name);
        }

        void OnActiveSceneChanged(UnityEngine.SceneManagement.Scene oldScene, UnityEngine.SceneManagement.Scene newScene)
        {
            ScheduleForcedRestore("active scene changed: " + newScene.name);
        }

        void Update()
        {
            bool inBuildScene = IsInBuildScene();

            // The whole card only appears in the build scene; elsewhere (main menu, flight, …)
            // it's meaningless and just clutters other UI. Visibility tracks the scene only —
            // we never fully hide the card via a hotkey, so there's always an on-screen handle.
            visible = inBuildScene;
            if (uiRoot != null && uiRoot.activeSelf != inBuildScene)
                uiRoot.SetActive(inBuildScene);

            // F9 (when the OS doesn't eat it — e.g. macOS Mission Control) toggles collapse, the
            // same as the header button. It only ever collapses/expands, never disappears.
            if (inBuildScene && Input.GetKeyDown(KeyCode.F9))
                ToggleCollapse();

            UpdateTargetFromGameSelection();
            if (Time.realtimeSinceStartup >= nextBlueprintAddressScan)
            {
                nextBlueprintAddressScan = Time.realtimeSinceStartup + 2f;
                PartIdBridge.EnsureBlueprintPids(false);
            }
            WatchRuntimePartList();
            if (!RunForcedRestoreIfNeeded())
                RestoreSavedMassesFromPartVariables(false);

            if (inBuildScene)
                RefreshUiText();

            if (inBuildScene && PointerOverCard() && AnyMouseButtonHeld())
                BlockGameInputFor(0.75f);
        }

        static bool IsInBuildScene()
        {
            Type buildManagerType = FindType("SFS.Builds.BuildManager");
            if (buildManagerType == null)
                return false;

            object main = null;
            try
            {
                var mainField = buildManagerType.GetField("main", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                if (mainField != null)
                    main = mainField.GetValue(null);

                if (main == null)
                {
                    var mainProperty = buildManagerType.GetProperty("main", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                    if (mainProperty != null)
                        main = mainProperty.GetValue(null, null);
                }
            }
            catch
            {
                return false;
            }

            if (main is UnityEngine.Object unityMain)
                return unityMain != null;

            return main != null;
        }

        // ── Layout constants (logical px against the 1600x900 reference resolution) ──
        const float CardWidth = 300f;
        const float HeaderHeight = 36f;
        const float Pad = 14f;
        const float ExpandedHeight = 130f;

        void BuildCardUi()
        {
            EnsureEventSystem();

            uiRoot = new GameObject("AbsoluteMassMod_CardCanvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            uiRoot.transform.SetParent(transform, false);

            var canvas = uiRoot.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = short.MaxValue;

            // Scale by screen height so the card tracks the game's own top-right buttons
            // regardless of the user's monitor resolution / DPI.
            var scaler = uiRoot.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1600f, 900f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 1f;

            // ── Card: anchored to the top-right corner, out of the build canvas. ──
            cardRect = CreateRect("Card", uiRoot.transform, new Vector2(CardWidth, ExpandedHeight));
            cardRect.anchorMin = new Vector2(1f, 1f);
            cardRect.anchorMax = new Vector2(1f, 1f);
            cardRect.pivot = new Vector2(1f, 1f);
            cardRect.anchoredPosition = new Vector2(-20f, -20f);
            AddImage(cardRect.gameObject, CardColor).raycastTarget = true;

            var outline = cardRect.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(1f, 1f, 1f, 0.28f);
            outline.effectDistance = new Vector2(1f, -1f);

            // Register with SFS's own touch system so clicks on the card don't fall through to
            // the build grid (Harmony input-blocking doesn't compile on Apple Silicon).
            var blocker = cardRect.gameObject.AddComponent<MassPanelTouchBlocker>();
            blocker.panel = cardRect;

            // ── Header: a full-width strip pinned to the top; drag handle + title + collapse. ──
            RectTransform header = CreateRect("Header", cardRect, Vector2.zero);
            header.anchorMin = new Vector2(0f, 1f);
            header.anchorMax = new Vector2(1f, 1f);
            header.pivot = new Vector2(0f, 1f);
            header.anchoredPosition = Vector2.zero;
            header.sizeDelta = new Vector2(0f, HeaderHeight);
            AddImage(header.gameObject, HeaderColor).raycastTarget = true;
            var drag = header.gameObject.AddComponent<CardDragHandle>();
            drag.card = cardRect;
            drag.owner = this;

            // Title fills the header row (minus the collapse button) and is vertically centred.
            Text title = CreateText("Title", header, "ReMass", 15, TextAnchor.MiddleLeft);
            title.color = new Color(1f, 1f, 1f, 0.9f);
            FillParent(title.rectTransform, Pad, 0f, HeaderHeight, 0f);

            RectTransform collapseBtn = CreateButton("Collapse", header, "–", ToggleCollapse);
            collapseBtn.anchorMin = new Vector2(1f, 1f);
            collapseBtn.anchorMax = new Vector2(1f, 1f);
            collapseBtn.pivot = new Vector2(1f, 1f);
            collapseBtn.anchoredPosition = Vector2.zero;
            collapseBtn.sizeDelta = new Vector2(HeaderHeight, HeaderHeight);
            var collapseImg = collapseBtn.GetComponent<Image>();
            if (collapseImg != null)
                collapseImg.color = new Color(0.30f, 0.33f, 0.38f, 1f);
            collapseButtonText = collapseBtn.GetComponentInChildren<Text>();
            if (collapseButtonText != null)
            {
                collapseButtonText.fontSize = 22;
                collapseButtonText.color = new Color(1f, 1f, 1f, 0.95f);
            }

            // ── Body: everything below the header; can be hidden when collapsed. ──
            bodyRect = CreateRect("Body", cardRect, Vector2.zero);
            bodyRect.anchorMin = new Vector2(0f, 1f);
            bodyRect.anchorMax = new Vector2(1f, 1f);
            bodyRect.pivot = new Vector2(0f, 1f);
            bodyRect.anchoredPosition = new Vector2(0f, -HeaderHeight);
            bodyRect.sizeDelta = new Vector2(0f, ExpandedHeight - HeaderHeight);

            float innerW = CardWidth - Pad * 2f;

            // Row 1 — selected part name + current mass.
            targetText = CreateText("Target", bodyRect, "Select a part", 16, TextAnchor.MiddleLeft);
            targetText.supportRichText = true;
            targetText.color = new Color(0.82f, 0.82f, 0.82f, 1f);
            Place(targetText.rectTransform, Pad, 12f, innerW, 24f);

            // Row 2 — mass input.
            massField = CreateInputField("MassInput", bodyRect, massInput);
            Place(massField.GetComponent<RectTransform>(), Pad, 42f, innerW, 40f);
            massField.onValueChanged.AddListener(value =>
            {
                massInput = value;
                editingInput = true;
            });
            massField.onEndEdit.AddListener(OnInputEndEdit);

            // Row 3 — status / hint line (dual purpose: grey hint, or amber error).
            statusText = CreateText("Status", bodyRect, "", 12, TextAnchor.MiddleLeft);
            Place(statusText.rectTransform, Pad, 86f, innerW, 18f);

            ApplyCollapsedState();
        }

        void ToggleCollapse()
        {
            collapsed = !collapsed;
            ApplyCollapsedState();
            BlockGameInputFor(0.5f);
        }

        void ApplyCollapsedState()
        {
            if (bodyRect != null)
                bodyRect.gameObject.SetActive(!collapsed);

            if (cardRect != null)
                cardRect.sizeDelta = new Vector2(CardWidth, collapsed ? HeaderHeight : ExpandedHeight);

            if (collapseButtonText != null)
                collapseButtonText.text = collapsed ? "+" : "–";
        }

        void OnInputEndEdit(string value)
        {
            editingInput = false;

            // Apply ONLY on an explicit Enter/Return submit — never on focus loss. onEndEdit also
            // fires when the field loses focus, and that usually happens because the user just
            // clicked a different part in the world. Committing then would overwrite that freshly
            // selected part's mass with whatever text was left in the box (the "select-anything-
            // and-it-gets-rewritten" bug). Enter-only makes selecting parts safe; on plain focus
            // loss we leave the part alone and RefreshUiText re-reads the new part's mass.
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                ApplyMassFromInput();
        }

        void RefreshUiText()
        {
            if (targetText == null)
                return;

            if (!IsUsablePart(selectedPart))
                selectedPart = null;

            if (selectedPart == null)
            {
                targetText.text = "<color=#777>No part selected</color>";
                lastAutoReadPartId = int.MinValue;
            }
            else
            {
                bool haveMass = TryReadMass(selectedPart, out double currentMass, out _);
                if (haveMass)
                    lastMass = currentMass;

                string partName = DescribePart(selectedPart);
                targetText.text = haveMass
                    ? "<color=#ffffff>" + partName + "</color>   <color=#8ecfff>" + Format(currentMass) + " t</color>"
                    : "<color=#ffffff>" + partName + "</color>";

                // Auto-populate the input field when the selection changes (but never overwrite
                // what the user is currently typing).
                if (!editingInput && haveMass && TryGetPartId(selectedPart, out int id) && id != lastAutoReadPartId)
                {
                    lastAutoReadPartId = id;
                    massInput = Format(currentMass);
                    if (massField != null && massField.text != massInput)
                        massField.text = massInput;
                }
            }

            // Status line stays empty normally (clean look); it only shows an amber message when
            // something goes wrong, e.g. an unparseable input.
            if (string.IsNullOrEmpty(status))
            {
                statusText.text = "";
            }
            else
            {
                statusText.text = status;
                statusText.color = new Color(1f, 0.7f, 0.35f, 0.95f);
            }
        }

        bool PointerOverCard()
        {
            if (!visible || cardRect == null)
                return false;

            return RectTransformUtility.RectangleContainsScreenPoint(cardRect, Input.mousePosition, null);
        }

        static bool AnyMouseButtonHeld()
        {
            return Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2);
        }

        static void BlockGameInputFor(float seconds)
        {
            blockInputUntil = Mathf.Max(blockInputUntil, Time.realtimeSinceStartup + seconds);
        }

        static void EnsureEventSystem()
        {
            if (UnityEngine.Object.FindObjectOfType<EventSystem>() != null)
                return;

            var eventSystem = new GameObject("AbsoluteMassMod_EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            DontDestroyOnLoad(eventSystem);
        }

        static RectTransform CreateRect(string name, Transform parent, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rect = go.GetComponent<RectTransform>();
            rect.sizeDelta = size;
            return rect;
        }

        static Image AddImage(GameObject go, Color color)
        {
            var image = go.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = true;
            return image;
        }

        static Text CreateText(string name, Transform parent, string value, int fontSize, TextAnchor alignment)
        {
            var rect = CreateRect(name, parent, Vector2.zero);
            var text = rect.gameObject.AddComponent<Text>();
            text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            text.fontSize = fontSize;
            text.color = Color.white;
            text.alignment = alignment;
            text.text = value;
            text.raycastTarget = false;
            return text;
        }

        // Creates a button with a centred label. The caller positions the returned rect.
        static RectTransform CreateButton(string name, Transform parent, string label, UnityEngine.Events.UnityAction action)
        {
            var rect = CreateRect(name, parent, new Vector2(40f, 40f));
            var image = AddImage(rect.gameObject, ButtonColor);
            var button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(action);

            Text text = CreateText("Text", rect, label, 17, TextAnchor.MiddleCenter);
            Stretch(text.rectTransform, 0f, 0f, 0f, 0f);
            return rect;
        }

        static InputField CreateInputField(string name, Transform parent, string value)
        {
            var rect = CreateRect(name, parent, new Vector2(180f, 40f));
            var image = AddImage(rect.gameObject, new Color(0.03f, 0.03f, 0.03f, 0.98f));

            var fieldOutline = rect.gameObject.AddComponent<Outline>();
            fieldOutline.effectColor = new Color(1f, 1f, 1f, 0.18f);
            fieldOutline.effectDistance = new Vector2(1f, -1f);

            var input = rect.gameObject.AddComponent<InputField>();
            input.targetGraphic = image;

            Text text = CreateText("Text", rect, value, 17, TextAnchor.MiddleLeft);
            text.color = Color.white;
            Stretch(text.rectTransform, 12f, 4f, 12f, 4f);
            input.textComponent = text;
            input.text = value;

            Text placeholder = CreateText("Placeholder", rect, "mass in tons", 17, TextAnchor.MiddleLeft);
            placeholder.color = new Color(1f, 1f, 1f, 0.3f);
            Stretch(placeholder.rectTransform, 12f, 4f, 12f, 4f);
            input.placeholder = placeholder;

            return input;
        }

        // Positions rect against its parent's TOP-LEFT corner: x grows right, yTop grows down
        // (both positive). pivot is top-left, so the rect never overflows in a surprising
        // direction. This is the single positioning primitive used by the whole card.
        static void Place(RectTransform rect, float x, float yTop, float w, float h)
        {
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(x, -yTop);
            rect.sizeDelta = new Vector2(w, h);
        }

        // Stretches rect horizontally across its parent, top-anchored, with an explicit height.
        static void FillParent(RectTransform rect, float left, float top, float height, float right)
        {
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.offsetMin = new Vector2(left, -top - height);
            rect.offsetMax = new Vector2(-right, -top);
        }

        static void Stretch(RectTransform rect, float left, float top, float right, float bottom)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(left, bottom);
            rect.offsetMax = new Vector2(-right, -top);
        }

        public class CardDragHandle : MonoBehaviour, IBeginDragHandler, IDragHandler, IPointerDownHandler
        {
            public RectTransform card;
            public AbsoluteMassWindow owner;
            Vector2 offset;

            public void OnPointerDown(PointerEventData eventData)
            {
                BlockGameInputFor(0.75f);
            }

            public void OnBeginDrag(PointerEventData eventData)
            {
                BlockGameInputFor(0.75f);
                RectTransformUtility.ScreenPointToLocalPointInRectangle(card.parent as RectTransform, eventData.position, eventData.pressEventCamera, out Vector2 localPoint);
                offset = card.anchoredPosition - localPoint;
            }

            public void OnDrag(PointerEventData eventData)
            {
                BlockGameInputFor(0.75f);
                RectTransformUtility.ScreenPointToLocalPointInRectangle(card.parent as RectTransform, eventData.position, eventData.pressEventCamera, out Vector2 localPoint);
                card.anchoredPosition = localPoint + offset;
            }
        }

        void ApplyMassFromInput()
        {
            if (string.IsNullOrWhiteSpace(massInput))
            {
                status = "";
                return;
            }

            if (!double.TryParse(massInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                status = "Not a number";
                return;
            }

            ApplyMass(value);
        }

        void ApplyMass(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                status = "Not a finite number";
                return;
            }

            object targetPart = GetTargetPart();
            if (targetPart == null)
            {
                status = "Select a part first";
                return;
            }

            if (TrySetMass(targetPart, value, out string _))
            {
                lastMass = value;
                massInput = Format(value);
                if (massField != null && massField.text != massInput)
                    massField.text = massInput;
                RememberEditedMass(targetPart, value);
                RefreshMass(targetPart);
                SaveBuildPersistent();
                PartIdBridge.EnsureBlueprintPids(true);
                WriteSidecarMass(targetPart, value);
                status = "";
            }
            else
            {
                status = "Could not set mass";
                Debug.Log("[ReMass] Failed to set mass on " + targetPart.GetType().FullName);
            }
        }

        void UpdateTargetFromGameSelection()
        {
            object current = FindSelectedPart();
            if (IsUsablePart(current))
                selectedPart = current;
        }

        object GetTargetPart()
        {
            object current = FindSelectedPart();
            if (IsUsablePart(current))
                selectedPart = current;

            return IsUsablePart(selectedPart) ? selectedPart : null;
        }

        static void RememberEditedMass(object part, double mass)
        {
            if (TryGetPartId(part, out int id))
                editedMassByPartId[id] = mass;
        }

        static bool TryGetPartId(object part, out int id)
        {
            id = 0;

            try
            {
                if (part is UnityEngine.Object unityObject && unityObject != null)
                {
                    id = unityObject.GetInstanceID();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        static bool IsUsablePart(object part)
        {
            if (part == null)
                return false;

            try
            {
                if (part is UnityEngine.Object unityObject && unityObject == null)
                    return false;
            }
            catch
            {
                return false;
            }

            return part.GetType().FullName == "SFS.Parts.Part";
        }

        void ScheduleForcedRestore(string reason)
        {
            float now = Time.realtimeSinceStartup;
            bool wasInactive = now >= forcedRestoreUntil;

            forcedRestoreUntil = Math.Max(forcedRestoreUntil, now + 4f);
            nextForcedRestore = 0f;
            nextSavedMassScan = 0f;

            if (wasInactive)
                Debug.Log("[ReMass] Scheduled forced mass restore after " + reason + ".");
        }

        bool RunForcedRestoreIfNeeded()
        {
            float now = Time.realtimeSinceStartup;
            if (now > forcedRestoreUntil)
                return false;

            if (now < nextForcedRestore)
                return true;

            nextForcedRestore = now + 0.25f;
            RestoreSavedMassesFromPartVariables(true);
            return true;
        }

        void WatchRuntimePartList()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextRuntimePartWatch)
                return;

            nextRuntimePartWatch = now + 0.5f;

            int signature = GetRuntimePartSignature(out int count);
            if (signature == lastRuntimePartSignature)
                return;

            bool firstScan = lastRuntimePartSignature == int.MinValue;
            lastRuntimePartSignature = signature;

            if (count > 0)
            {
                string reason = firstScan ? "runtime parts detected" : "runtime part list rebuilt";
                ScheduleForcedRestore(reason + " (" + count + " parts)");
            }
        }

        static int GetRuntimePartSignature(out int count)
        {
            count = 0;

            Type partType = FindType("SFS.Parts.Part");
            if (partType == null)
                return 0;

            UnityEngine.Object[] parts;
            try
            {
                parts = UnityEngine.Object.FindObjectsOfType(partType);
            }
            catch
            {
                return 0;
            }

            var ids = new List<int>();
            foreach (object part in parts)
            {
                if (!IsUsablePart(part))
                    continue;

                if (TryGetPartId(part, out int id))
                    ids.Add(id);
            }

            ids.Sort();
            count = ids.Count;

            unchecked
            {
                int hash = 17;
                foreach (int id in ids)
                    hash = hash * 31 + id;

                return hash * 31 + count;
            }
        }

        void RestoreSavedMassesFromPartVariables(bool force)
        {
            if (!force && Time.realtimeSinceStartup < nextSavedMassScan)
                return;

            nextSavedMassScan = Time.realtimeSinceStartup + 0.5f;
            // Use the cached parse (false), never a forced full re-parse: PartId refreshes its
            // cache automatically when the blueprint file changes, so forcing it every scan just
            // re-parses the whole blueprint needlessly and stutters large craft.
            PartIdBridge.EnsureBlueprintPids(false);

            Type partType = FindType("SFS.Parts.Part");
            if (partType == null)
                return;

            UnityEngine.Object[] parts;
            try
            {
                parts = UnityEngine.Object.FindObjectsOfType(partType);
            }
            catch
            {
                return;
            }

            bool saveNeeded = false;
            foreach (object part in parts)
            {
                if (!IsUsablePart(part))
                    continue;

                if (!TryReadSidecarMass(part, out double savedMass))
                    continue;

                if (double.IsNaN(savedMass) || double.IsInfinity(savedMass))
                    continue;

                RememberEditedMass(part, savedMass);

                bool haveId = TryGetPartId(part, out int id);

                // If we've already applied this exact saved value to this part once, don't keep
                // re-applying it every frame. The part may read back slightly different (the
                // engine floors MassModule mass at 0.01t), and retrying forever would fight the
                // engine and spam the log — the very "resetting" behaviour we're fixing. A real
                // change (user edits the value, or the part is rebuilt via `force`) breaks out.
                bool alreadyRestored = haveId && restoredMassByPartId[id] is double pm && Math.Abs(pm - savedMass) < 1e-6d;
                if (alreadyRestored && !force)
                    continue;

                bool needsRestore = !TryReadMass(part, out double currentMass, out _) || Math.Abs(currentMass - savedMass) > 0.005d;
                if (!needsRestore && !force)
                    continue;

                if (TrySetMass(part, savedMass, out string target))
                {
                    RefreshMass(part);
                    saveNeeded = saveNeeded || needsRestore;

                    if (haveId)
                    {
                        bool firstTime = !(restoredMassByPartId[id] is double);
                        restoredMassByPartId[id] = savedMass;
                        if (firstTime || needsRestore)
                        {
                            string verified = TryReadMass(part, out double verifiedMass, out _) ? ", verified " + Format(verifiedMass) : "";
                            Debug.Log("[ReMass] Restored saved sidecar mass " + Format(savedMass) + " via " + target + verified);
                        }
                    }
                }
            }

            if (saveNeeded)
                SaveBuildPersistent();
        }

        static object FindSelectedPart()
        {
            object fromBuildGrid = FindPartFromBuildGrid();
            if (fromBuildGrid != null)
                return fromBuildGrid;

            object fromSelector = FindPartFromBuildSelector();
            if (fromSelector != null)
                return fromSelector;

            Type partType = FindType("SFS.Parts.Part");
            if (partType == null)
                return null;

            UnityEngine.Object[] parts;
            try
            {
                parts = UnityEngine.Object.FindObjectsOfType(partType);
            }
            catch
            {
                return null;
            }

            foreach (object part in parts)
            {
                if (IsSelected(part))
                    return part;
            }

            return null;
        }

        static object FindPartFromBuildGrid()
        {
            Type buildGridType = FindType("SFS.Builds.BuildGrid");
            if (buildGridType == null)
                return null;

            foreach (object grid in GetBuildGridCandidates(buildGridType))
            {
                MethodInfo method = buildGridType.GetMethod("GetSelectedParts", AllMembers, null, Type.EmptyTypes, null);
                if (method == null)
                    continue;

                try
                {
                    object result = method.Invoke(grid, null);
                    object part = NormalizePart(result);
                    if (part != null)
                        return part;
                }
                catch
                {
                }
            }

            return null;
        }

        static object[] GetBuildGridCandidates(Type buildGridType)
        {
            ArrayList list = new ArrayList();

            foreach (object grid in GetSingletonsAndInstances(buildGridType))
                AddUnique(list, grid);

            foreach (string ownerName in new[] { "SFS.Builds.BuildManager", "SFS.Builds.BuildState" })
            {
                Type ownerType = FindType(ownerName);
                if (ownerType == null)
                    continue;

                foreach (object owner in GetSingletonsAndInstances(ownerType))
                {
                    object grid = GetMemberValue(ownerType, owner, "buildGrid");
                    if (grid != null)
                        AddUnique(list, grid);
                }
            }

            return list.Cast<object>().ToArray();
        }

        static bool TryGetRuntimePartIndex(object part, out int index)
        {
            index = -1;
            if (!IsUsablePart(part))
                return false;

            Type buildGridType = FindType("SFS.Builds.BuildGrid");
            if (buildGridType == null)
                return false;

            foreach (object grid in GetBuildGridCandidates(buildGridType))
            {
                object activeGrid = GetMemberValue(grid.GetType(), grid, "activeGrid");
                if (TryGetPartIndexFromPartGrid(activeGrid, part, out index))
                    return true;

                object inactiveGrid = GetMemberValue(grid.GetType(), grid, "inactiveGrid");
                if (TryGetPartIndexFromPartGrid(inactiveGrid, part, out index))
                    return true;
            }

            return false;
        }

        static bool TryGetPartIndexFromPartGrid(object partGrid, object part, out int index)
        {
            index = -1;
            if (partGrid == null)
                return false;

            object partsHolder = GetMemberValue(partGrid.GetType(), partGrid, "partsHolder");
            if (TryGetPartIndexFromCollection(partsHolder, part, out index))
                return true;

            return TryGetPartIndexFromCollection(partGrid, part, out index);
        }

        static bool TryGetPartIndexFromCollection(object source, object part, out int index)
        {
            index = -1;
            if (source == null)
                return false;

            object parts = null;
            MethodInfo getArray = source.GetType().GetMethod("GetArray", AllMembers, null, Type.EmptyTypes, null);
            if (getArray != null)
            {
                try
                {
                    parts = getArray.Invoke(source, null);
                }
                catch
                {
                }
            }

            if (parts == null)
                parts = GetMemberValue(source.GetType(), source, "parts");

            if (!(parts is IEnumerable enumerable) || parts is string)
                return false;

            int currentIndex = 0;
            foreach (object candidate in enumerable)
            {
                if (SameUnityObject(candidate, part))
                {
                    index = currentIndex;
                    return true;
                }

                currentIndex++;
            }

            return false;
        }

        static bool SameUnityObject(object a, object b)
        {
            if (ReferenceEquals(a, b))
                return true;

            try
            {
                if (a is UnityEngine.Object unityA && b is UnityEngine.Object unityB)
                    return unityA == unityB;
            }
            catch
            {
            }

            return false;
        }

        static object FindPartFromBuildSelector()
        {
            Type selectorType = FindType("SFS.Builds.BuildSelector");
            if (selectorType == null)
                return null;

            object[] selectors = GetSingletonsAndInstances(selectorType);
            foreach (object selector in selectors)
            {
                object part = ExtractPartLike(selector);
                if (part != null)
                    return part;
            }

            object staticPart = ExtractPartLike(selectorType);
            return staticPart;
        }

        static object[] GetSingletonsAndInstances(Type type)
        {
            ArrayList list = new ArrayList();

            foreach (string name in new[] { "main", "Main", "instance", "Instance" })
            {
                object value = GetMemberValue(type, null, name);
                if (value != null)
                    list.Add(value);
            }

            try
            {
                foreach (object obj in UnityEngine.Object.FindObjectsOfType(type))
                    if (obj != null)
                        list.Add(obj);
            }
            catch
            {
            }

            return list.Cast<object>().Distinct().ToArray();
        }

        static object ExtractPartLike(object source)
        {
            if (source == null)
                return null;

            Type partType = FindType("SFS.Parts.Part");
            if (partType != null && partType.IsInstanceOfType(source))
                return source;

            Type type = source as Type ?? source.GetType();
            object instance = source is Type ? null : source;

            foreach (string name in new[] { "CurrentPart", "currentPart", "selected", "Selected", "currentSelected", "CurrentSelected" })
            {
                object value = GetMemberValue(type, instance, name);
                object part = NormalizePart(value);
                if (part != null)
                    return part;
            }

            foreach (MemberInfo member in type.GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("selected", StringComparison.OrdinalIgnoreCase) < 0 &&
                    member.Name.IndexOf("part", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                object value = GetMemberValue(member, instance);
                object part = NormalizePart(value);
                if (part != null)
                    return part;
            }

            return null;
        }

        static object NormalizePart(object value)
        {
            if (value == null)
                return null;

            Type partType = FindType("SFS.Parts.Part");
            if (partType != null && partType.IsInstanceOfType(value))
                return value;

            if (value is IEnumerable enumerable && !(value is string))
            {
                foreach (object item in enumerable)
                {
                    object part = NormalizePart(item);
                    if (part != null)
                        return part;
                }
            }

            object nested = ExtractDirectPart(value);
            return nested;
        }

        static object ExtractDirectPart(object value)
        {
            if (value == null)
                return null;

            Type partType = FindType("SFS.Parts.Part");
            if (partType == null)
                return null;

            Type type = value.GetType();
            foreach (MemberInfo member in type.GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("part", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                object candidate = GetMemberValue(member, value);
                if (candidate != null && partType.IsInstanceOfType(candidate))
                    return candidate;
            }

            return null;
        }

        static bool IsSelected(object part)
        {
            foreach (string name in new[] { "Selected", "IsSelected", "selected", "isSelected" })
            {
                object value = GetMemberValue(part.GetType(), part, name);
                if (value is bool selected)
                    return selected;
            }

            return false;
        }

        public static bool TryReadMass(object part, out double mass, out string source)
        {
            foreach (object target in GetMassTargets(part))
            {
                if (TryReadNumericMember(target, out mass, out source))
                {
                    source = target.GetType().Name + "." + source;
                    return true;
                }
            }

            mass = 0d;
            source = "";
            return false;
        }

        public static bool TrySetMass(object part, double value, out string targetName)
        {
            foreach (object target in GetMassTargets(part))
            {
                if (TrySetPreferredMassMember(target, value, out targetName))
                {
                    targetName = target.GetType().Name + "." + targetName;
                    return true;
                }
            }

            targetName = "";
            return false;
        }

        static object[] GetMassTargets(object part)
        {
            ArrayList list = new ArrayList();
            if (part == null)
                return new object[0];

            AddUnique(list, part);

            if (part is Component component)
            {
                foreach (Component c in component.gameObject.GetComponents<Component>())
                    if (c != null && c.GetType().Name.IndexOf("Mass", StringComparison.OrdinalIgnoreCase) >= 0)
                        AddUnique(list, c);

                foreach (Component c in component.gameObject.GetComponents<Component>())
                    if (c != null)
                        AddUnique(list, c);
            }

            foreach (MemberInfo member in part.GetType().GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("mass", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                object value = GetMemberValue(member, part);
                if (value != null && !(value is string) && !IsPrimitiveNumber(value.GetType()))
                    AddUnique(list, value);
            }

            return list.Cast<object>().ToArray();
        }

        static bool WriteSidecarMass(object part, double mass)
        {
            if (!PartIdBridge.TryGetPidForPart(part, out string address, out string partKey))
            {
                Debug.Log("[ReMass] Could not find pid for target part.");
                return false;
            }

            bool wrote = PartIdBridge.SetDouble(address, MassRecordOwner, MassRecordKey, mass);
            if (wrote)
                Debug.Log("[ReMass] Wrote mass " + Format(mass) + " to PartId pid record " + address + " (" + partKey + ").");

            return wrote;
        }

        static bool TryReadSidecarMass(object part, out double mass)
        {
            mass = 0d;

            if (PartIdBridge.TryGetDouble(part, MassRecordOwner, MassRecordKey, out mass))
                return true;

            LoadSidecar();

            if (!TryGetBlueprintAddressForPart(part, out string address, out string partKey))
                return false;

            object value = sidecarMassByKey[address];
            if (value is double saved)
            {
                mass = saved;
                PartIdBridge.SetDouble(address, MassRecordOwner, MassRecordKey, mass);
                return true;
            }

            object legacy = legacyMassByPartKey[partKey];
            if (legacy is double legacyMass)
            {
                sidecarMassByKey[address] = legacyMass;
                sidecarPartKeyByAddress[address] = partKey;
                sidecarAddressByPartKey[partKey] = address;
                SaveSidecar();
                mass = legacyMass;
                PartIdBridge.SetDouble(address, MassRecordOwner, MassRecordKey, mass);
                return true;
            }

            return false;
        }

        static void LoadSidecar()
        {
            if (sidecarLoaded)
                return;

            sidecarLoaded = true;
            sidecarMassByKey.Clear();
            sidecarAddressByPartKey.Clear();
            sidecarPartKeyByAddress.Clear();
            legacyMassByPartKey.Clear();

            string path = GetSidecarPath();
            if (!File.Exists(path))
                return;

            try
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    string[] parts = line.Split('\t');
                    if (parts.Length >= 3)
                    {
                        string address = NormalizeBlueprintAddress(parts[0]);
                        string partKey = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
                        if (string.IsNullOrEmpty(address) ||
                            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double savedMass))
                            continue;

                        sidecarMassByKey[address] = savedMass;
                        sidecarPartKeyByAddress[address] = partKey;
                        sidecarAddressByPartKey[partKey] = address;
                        continue;
                    }

                    if (parts.Length != 2)
                        continue;

                    string key = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
                    if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double mass))
                        legacyMassByPartKey[key] = mass;
                }
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Load sidecar failed: " + ex);
            }
        }

        static bool SaveSidecar()
        {
            string path = GetSidecarPath();

            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                using (var writer = new StreamWriter(path, false, Encoding.UTF8))
                {
                    foreach (DictionaryEntry entry in sidecarMassByKey)
                    {
                        if (!(entry.Key is string address) || !(entry.Value is double mass))
                            continue;

                        string partKey = sidecarPartKeyByAddress[address] as string ?? "";
                        writer.Write(address);
                        writer.Write('\t');
                        writer.Write(Convert.ToBase64String(Encoding.UTF8.GetBytes(partKey)));
                        writer.Write('\t');
                        writer.WriteLine(mass.ToString("R", CultureInfo.InvariantCulture));
                    }
                }

                Debug.Log("[ReMass] Wrote sidecar mass file: " + path);
                return true;
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Save sidecar failed: " + ex);
                return false;
            }
        }

        static string GetSidecarPath()
        {
            string appRoot = GetGameAppRootPath();
            if (!string.IsNullOrEmpty(appRoot))
                return Path.Combine(appRoot, "Mods", "ReMass", "mass-records.tsv");

            return Path.Combine(Application.persistentDataPath, "ReMass", "mass-records.tsv");
        }

        static void EnsureRecordFileExists()
        {
            try
            {
                string path = GetSidecarPath();
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                if (!File.Exists(path))
                    File.WriteAllText(path, "");
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Create mass records file failed: " + ex);
            }
        }

        static bool TryGetBlueprintAddressForPart(object part, out string address, out string partKey)
        {
            address = null;
            partKey = null;

            // Ask PartId for the deterministic pid (an O(1) cache lookup) and stop there. The old
            // fallback below walked the build grid to find this part's index (O(N)) once per part,
            // which during a full restore was O(N²) and froze large craft for many seconds. If
            // PartId can't resolve it from its cache, we just skip this part on this pass.
            if (PartIdBridge.TryGetPidForPart(part, out address, out partKey))
                return true;

            TryBuildPartKey(part, out partKey);
            return false;
        }

        static bool TryGetOnlyBlueprintAddress(out string address, out string partKey)
        {
            address = null;
            partKey = null;

            if (blueprintAddressByPartIndex.Count != 1)
                return false;

            foreach (DictionaryEntry entry in blueprintAddressByPartIndex)
            {
                address = entry.Value as string;
                partKey = blueprintPartKeyByPartIndex[entry.Key] as string ?? "index:" + Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                return !string.IsNullOrEmpty(address);
            }

            return false;
        }

        static void EnsureBlueprintAddresses(bool force)
        {
            PartIdBridge.EnsureBlueprintPids(force);
        }

        static bool EnsureBlueprintFileAddresses(string path, bool updateRuntimeCache, bool force)
        {
            DateTime writeTime;
            try
            {
                writeTime = File.GetLastWriteTimeUtc(path);
            }
            catch
            {
                return false;
            }

            if (updateRuntimeCache && !force && path == blueprintAddressPath && writeTime == blueprintAddressWriteTimeUtc && blueprintAddressByPartKey.Count > 0)
                return true;

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Read blueprint failed: " + ex);
                return false;
            }

            List<BlueprintPartRecord> records = ParseBlueprintParts(text);
            if (records.Count == 0)
            {
                if (force)
                    Debug.Log("[ReMass] Blueprint parsed with 0 parts: " + path);
                return false;
            }

            bool changed = false;
            bool sidecarChanged = false;
            var replacements = new List<BlueprintReplacement>();
            var usedAddresses = new Hashtable();

            if (updateRuntimeCache)
            {
                blueprintAddressByPartKey.Clear();
                blueprintAddressByPartIndex.Clear();
                blueprintPartKeyByPartIndex.Clear();
            }

            foreach (BlueprintPartRecord record in records)
            {
                if (string.IsNullOrEmpty(record.PartKey))
                    continue;

                string address = NormalizeBlueprintAddress(record.Address);
                bool needsRewrite = record.NeedsAddressRewrite;

                if (string.IsNullOrEmpty(address))
                {
                    address = NormalizeBlueprintAddress(sidecarAddressByPartKey[record.PartKey] as string);
                    if (string.IsNullOrEmpty(address))
                        address = NewBlueprintAddress();

                    needsRewrite = true;
                }

                if (usedAddresses[address] != null)
                {
                    address = NewBlueprintAddress();
                    needsRewrite = true;
                }

                usedAddresses[address] = true;

                string cleanedJson = CleanLegacyMassVariable(record.Json);
                string updatedJson = needsRewrite ? AddOrReplaceBlueprintAddress(cleanedJson, address) : cleanedJson;
                if (updatedJson != record.Json)
                {
                    replacements.Add(new BlueprintReplacement(record.Start, record.Length, updatedJson));
                    changed = true;
                }

                if (updateRuntimeCache)
                {
                    blueprintAddressByPartKey[record.PartKey] = address;
                    blueprintAddressByPartIndex[record.Index] = address;
                    blueprintPartKeyByPartIndex[record.Index] = record.PartKey;
                }

                sidecarAddressByPartKey[record.PartKey] = address;
                sidecarPartKeyByAddress[address] = record.PartKey;

                object legacyMass = legacyMassByPartKey[record.PartKey];
                if (legacyMass is double migratedMass && sidecarMassByKey[address] == null)
                {
                    sidecarMassByKey[address] = migratedMass;
                    sidecarChanged = true;
                }
            }

            if (changed && replacements.Count > 0)
            {
                replacements.Sort((a, b) => b.Start.CompareTo(a.Start));
                var builder = new StringBuilder(text);
                foreach (BlueprintReplacement replacement in replacements)
                {
                    builder.Remove(replacement.Start, replacement.Length);
                    builder.Insert(replacement.Start, replacement.Text);
                }

                try
                {
                    File.WriteAllText(path, builder.ToString());
                    writeTime = File.GetLastWriteTimeUtc(path);
                    Debug.Log("[ReMass] Wrote blueprint pid codes: " + path);
                }
                catch (Exception ex)
                {
                    Debug.Log("[ReMass] Write blueprint pid codes failed: " + ex);
                    return false;
                }
            }

            if (sidecarChanged)
                SaveSidecar();

            if (updateRuntimeCache)
            {
                blueprintAddressPath = path;
                blueprintAddressWriteTimeUtc = writeTime;
            }

            return true;
        }

        static void EnsureSavedBlueprintAddresses()
        {
            string appRoot = GetGameAppRootPath();
            if (string.IsNullOrEmpty(appRoot))
                return;

            string blueprintsRoot = Path.Combine(appRoot, "Saving", "Blueprints");
            if (!Directory.Exists(blueprintsRoot))
                return;

            try
            {
                foreach (string blueprintPath in Directory.GetFiles(blueprintsRoot, "Blueprint.txt", SearchOption.AllDirectories))
                    EnsureBlueprintFileAddresses(blueprintPath, false, false);
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] Scan saved blueprints failed: " + ex);
            }
        }

        static string FindCurrentBlueprintPath()
        {
            string appRoot = GetGameAppRootPath();
            if (string.IsNullOrEmpty(appRoot))
                return null;

            string worlds = Path.Combine(appRoot, "Saving", "Worlds");
            if (!Directory.Exists(worlds))
                return null;

            string best = null;
            DateTime bestTime = DateTime.MinValue;

            try
            {
                foreach (string world in Directory.GetDirectories(worlds))
                {
                    string candidate = Path.Combine(world, "BlueprintPersistent", "Blueprint.txt");
                    if (!File.Exists(candidate))
                        continue;

                    DateTime time = File.GetLastWriteTimeUtc(candidate);
                    if (time > bestTime)
                    {
                        bestTime = time;
                        best = candidate;
                    }
                }
            }
            catch
            {
            }

            return best;
        }

        static string GetGameAppRootPath()
        {
            try
            {
                DirectoryInfo dir = new DirectoryInfo(Application.dataPath);
                while (dir != null)
                {
                    string savingPath = Path.Combine(dir.FullName, "Saving", "Worlds");
                    string modsPath = Path.Combine(dir.FullName, "Mods");
                    if (Directory.Exists(savingPath) && Directory.Exists(modsPath))
                        return dir.FullName;

                    if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                        return dir.FullName;

                    dir = dir.Parent;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        static List<BlueprintPartRecord> ParseBlueprintParts(string text)
        {
            var records = new List<BlueprintPartRecord>();
            int partsName = text.IndexOf("\"parts\"", StringComparison.Ordinal);
            if (partsName < 0)
                return records;

            int arrayStart = text.IndexOf('[', partsName);
            if (arrayStart < 0)
                return records;

            int arrayEnd = FindMatching(text, arrayStart, '[', ']');
            if (arrayEnd < 0)
                return records;

            int index = arrayStart + 1;
            while (index < arrayEnd)
            {
                int objectStart = text.IndexOf('{', index);
                if (objectStart < 0 || objectStart >= arrayEnd)
                    break;

                int objectEnd = FindMatching(text, objectStart, '{', '}');
                if (objectEnd < 0 || objectEnd > arrayEnd)
                    break;

                string json = text.Substring(objectStart, objectEnd - objectStart + 1);
                if (TryParseBlueprintPart(json, out BlueprintPartRecord record))
                {
                    record.Index = records.Count;
                    record.Start = objectStart;
                    record.Length = objectEnd - objectStart + 1;
                    record.Json = json;
                    records.Add(record);
                }

                index = objectEnd + 1;
            }

            return records;
        }

        static bool TryParseBlueprintPart(string json, out BlueprintPartRecord record)
        {
            record = new BlueprintPartRecord();

            Match nameMatch = Regex.Match(json, "\"n\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            Match positionMatch = Regex.Match(json, "\"p\"\\s*:\\s*\\{(?<body>.*?)\\}", RegexOptions.Singleline);
            if (!nameMatch.Success || !positionMatch.Success)
                return false;

            string name = UnescapeJsonString(nameMatch.Groups[1].Value);
            string positionBody = positionMatch.Groups["body"].Value;
            if (!TryReadJsonNumber(positionBody, "x", out float x) || !TryReadJsonNumber(positionBody, "y", out float y))
                return false;

            MatchCollection addressMatches = Regex.Matches(json, "\"" + BlueprintAddressKey + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            Match addressMatch = addressMatches.Count > 0 ? addressMatches[0] : Match.Empty;
            Match legacyAddressMatch = Regex.Match(json, "\"" + LegacyBlueprintAddressKey + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            Match badAddressMatch = Regex.Match(json, "\"" + BadBlueprintAddressKey + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            record.Name = name;
            record.Position = new Vector2(x, y);
            record.PartKey = BuildPartKey(name, record.Position);
            record.Address = addressMatch.Success
                ? UnescapeJsonString(addressMatch.Groups[1].Value)
                : legacyAddressMatch.Success
                    ? UnescapeJsonString(legacyAddressMatch.Groups[1].Value)
                    : badAddressMatch.Success ? UnescapeJsonString(badAddressMatch.Groups[1].Value) : "";
            record.NeedsAddressRewrite = addressMatches.Count != 1 || legacyAddressMatch.Success || badAddressMatch.Success || record.Address.StartsWith(LegacyBlueprintAddressPrefix, StringComparison.Ordinal);
            return true;
        }

        static int FindMatching(string text, int start, char open, char close)
        {
            bool inString = false;
            bool escaped = false;
            int depth = 0;

            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                    continue;
                }

                if (c == open)
                    depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
            }

            return -1;
        }

        static string AddOrReplaceBlueprintAddress(string json, string address)
        {
            json = CleanBlueprintAddressFields(json);
            string escapedAddress = EscapeJsonString(address);
            int close = json.LastIndexOf('}');
            if (close < 0)
                return json;

            string prefix = json.Substring(0, close).TrimEnd();
            return prefix + ",\n      \"" + BlueprintAddressKey + "\": \"" + escapedAddress + "\"\n    }";
        }

        static string CleanLegacyMassVariable(string json)
        {
            return Regex.Replace(
                json,
                "\\s*,?\\s*\"" + LegacySavedMassKey + "\"\\s*:\\s*(?:\"(?:\\\\.|[^\"\\\\])*\"|[-+0-9.Ee]+)",
                "",
                RegexOptions.Singleline);
        }

        static string CleanLegacyBlueprintAddress(string json)
        {
            json = Regex.Replace(
                json,
                "\\s*,?\\s*\"" + LegacyBlueprintAddressKey + "\"\\s*:\\s*\"(?:\\\\.|[^\"\\\\])*\"",
                "",
                RegexOptions.Singleline);

            return Regex.Replace(
                json,
                "\\s*,?\\s*\"" + BadBlueprintAddressKey + "\"\\s*:\\s*\"(?:\\\\.|[^\"\\\\])*\"",
                "",
                RegexOptions.Singleline);
        }

        static string CleanBlueprintAddressFields(string json)
        {
            json = Regex.Replace(
                json,
                "\\s*,?\\s*\"" + BlueprintAddressKey + "\"\\s*:\\s*\"(?:\\\\.|[^\"\\\\])*\"",
                "",
                RegexOptions.Singleline);

            return CleanLegacyBlueprintAddress(json);
        }

        static bool TryReadJsonNumber(string json, string name, out float value)
        {
            value = 0f;
            Match match = Regex.Match(json, "\"" + name + "\"\\s*:\\s*(\"?)([-+0-9.Ee]+)\\1");
            return match.Success && float.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        static string NewBlueprintAddress()
        {
            return BlueprintAddressPrefix + Guid.NewGuid().ToString("N");
        }

        static string NormalizeBlueprintAddress(string address)
        {
            if (string.IsNullOrEmpty(address))
                return address;

            return address.StartsWith(LegacyBlueprintAddressPrefix, StringComparison.Ordinal)
                ? BlueprintAddressPrefix + address.Substring(LegacyBlueprintAddressPrefix.Length)
                : address;
        }

        static string BuildSidecarKey(object part)
        {
            if (!IsUsablePart(part))
                return null;

            if (!TryGetPartName(part, out string name) || !TryGetPartPosition(part, out Vector2 position))
                return null;

            return name + "|" + RoundKey(position.x) + "|" + RoundKey(position.y);
        }

        static bool TryBuildPartKey(object part, out string key)
        {
            key = null;
            if (!TryGetPartName(part, out string name) || !TryGetPartPosition(part, out Vector2 position))
                return false;

            key = BuildPartKey(name, position);
            return true;
        }

        static string BuildPartKey(string name, Vector2 position)
        {
            return name + "|" + RoundKey(position.x) + "|" + RoundKey(position.y);
        }

        static string EscapeJsonString(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        static string UnescapeJsonString(string value)
        {
            return value.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        class BlueprintPartRecord
        {
            public int Index;
            public int Start;
            public int Length;
            public string Json;
            public string Name;
            public Vector2 Position;
            public string PartKey;
            public string Address;
            public bool NeedsAddressRewrite;
        }

        class BlueprintReplacement
        {
            public readonly int Start;
            public readonly int Length;
            public readonly string Text;

            public BlueprintReplacement(int start, int length, string text)
            {
                Start = start;
                Length = length;
                Text = text;
            }
        }

        static bool TryParseSidecarKey(string key, out string name, out Vector2 position)
        {
            name = "";
            position = Vector2.zero;

            string[] pieces = key.Split('|');
            if (pieces.Length != 3)
                return false;

            if (!float.TryParse(pieces[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(pieces[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                return false;

            name = pieces[0];
            position = new Vector2(x, y);
            return !string.IsNullOrEmpty(name);
        }

        static bool TryGetPartName(object part, out string name)
        {
            name = "";
            if (!IsUsablePart(part))
                return false;

            name = Convert.ToString(GetMemberValue(part.GetType(), part, "Name"), CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(name) && part is Component component && component != null)
            {
                try
                {
                    name = component.gameObject != null ? component.gameObject.name : "";
                }
                catch
                {
                    name = "";
                }
            }

            return !string.IsNullOrEmpty(name);
        }

        static bool TryGetPartPosition(object part, out Vector2 position)
        {
            position = Vector2.zero;

            object value = GetMemberValue(part.GetType(), part, "Position");
            if (TryExtractVector2(value, out position))
                return true;

            if (part is Component component)
            {
                try
                {
                    Vector3 local = component.transform.localPosition;
                    position = new Vector2(local.x, local.y);
                    return true;
                }
                catch
                {
                }
            }

            return false;
        }

        static bool TryExtractVector2(object value, out Vector2 vector)
        {
            vector = Vector2.zero;
            if (value == null)
                return false;

            if (value is Vector2 direct)
            {
                vector = direct;
                return true;
            }

            object x = GetMemberValue(value.GetType(), value, "x");
            object y = GetMemberValue(value.GetType(), value, "y");
            if (TryExtractNumber(x, out double xValue) && TryExtractNumber(y, out double yValue))
            {
                vector = new Vector2((float)xValue, (float)yValue);
                return true;
            }

            return false;
        }

        static string RoundKey(float value)
        {
            return Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        }

        static object GetDoubleVariables(object part)
        {
            if (!IsUsablePart(part))
                return null;

            object variablesModule = GetMemberValue(part.GetType(), part, "variablesModule");
            object doubleVariables = GetMemberValue(variablesModule?.GetType(), variablesModule, "doubleVariables");
            if (doubleVariables != null)
                return doubleVariables;

            if (part is Component component)
            {
                Component[] components;
                try
                {
                    components = component.gameObject.GetComponents<Component>();
                }
                catch
                {
                    return null;
                }

                foreach (Component candidate in components)
                {
                    if (candidate == null || candidate.GetType().FullName != "SFS.Variables.VariablesModule")
                        continue;

                    doubleVariables = GetMemberValue(candidate.GetType(), candidate, "doubleVariables");
                    if (doubleVariables != null)
                        return doubleVariables;
                }
            }

            return null;
        }

        static MethodInfo FindMethod(Type type, string name, int parameterCount)
        {
            if (type == null)
                return null;

            for (Type current = type; current != null; current = current.BaseType)
            {
                foreach (MethodInfo method in current.GetMethods(AllMembers))
                {
                    if (method.Name == name && method.GetParameters().Length == parameterCount)
                        return method;
                }
            }

            return null;
        }

        static void AddUnique(ArrayList list, object value)
        {
            if (value != null && !list.Contains(value))
                list.Add(value);
        }

        static bool TryReadNumericMember(object target, out double value, out string memberName)
        {
            if (TryReadPartMass(target, out value))
            {
                memberName = "mass.GetResult(true)";
                return true;
            }

            foreach (string name in new[] { "mass", "Mass", "dryMass", "DryMass", "baseMass", "BaseMass", "setMass", "SetMass" })
            {
                object memberValue = GetMemberValue(target.GetType(), target, name);
                if (TryExtractNumber(memberValue, out value))
                {
                    memberName = name;
                    return true;
                }
            }

            foreach (MemberInfo member in target.GetType().GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("mass", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                object memberValue = GetMemberValue(member, target);
                if (TryExtractNumber(memberValue, out value))
                {
                    memberName = member.Name;
                    return true;
                }
            }

            value = 0d;
            memberName = "";
            return false;
        }

        static bool TrySetPreferredMassMember(object target, double value, out string memberName)
        {
            // Density first: for parts with a MassModule (fuel tanks, structural parts) the
            // authoritative mass lives in MassModule.mass (area × density), which is also what we
            // read back. Overwriting Part.mass would silently no-op for those — we'd write one
            // field and read another. Parts without a MassModule (e.g. capsules) fall through to
            // Overwrite, which has no 0.01 floor so they can go arbitrarily light.
            if (target != null && target.GetType().FullName == "SFS.Parts.Part" && TrySetPartMassByDensity(target, value))
            {
                memberName = "MassModule.density";
                return true;
            }

            if (TryOverwritePartMass(target, value))
            {
                memberName = "mass.Overwrite(float)";
                return true;
            }

            foreach (string name in new[] { "mass", "Mass", "dryMass", "DryMass", "baseMass", "BaseMass", "setMass", "SetMass" })
            {
                if (TrySetMember(target, name, value))
                {
                    memberName = name;
                    return true;
                }
            }

            foreach (MemberInfo member in target.GetType().GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("mass", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (TrySetMember(member, target, value))
                {
                    memberName = member.Name;
                    return true;
                }
            }

            memberName = "";
            return false;
        }

        static bool TryReadPartMass(object target, out double value)
        {
            value = 0d;
            if (target == null || target.GetType().FullName != "SFS.Parts.Part")
                return false;

            object[] massModules = GetMassModules(target);
            if (massModules.Length > 0)
            {
                double total = 0d;
                int readCount = 0;

                foreach (object module in massModules)
                {
                    object massRef = GetMemberValue(module.GetType(), module, "mass");
                    if (TryExtractNumber(massRef, out double moduleMass))
                    {
                        total += moduleMass;
                        readCount++;
                    }
                    else if (TryReadModuleArea(module, out double area) &&
                             TryExtractNumber(GetMemberValue(module.GetType(), module, "density"), out double density))
                    {
                        total += area * density;
                        readCount++;
                    }
                }

                if (readCount > 0)
                {
                    value = total;
                    return true;
                }
            }

            object mass = GetMemberValue(target.GetType(), target, "mass");
            if (mass == null)
                return false;

            MethodInfo getResult = mass.GetType().GetMethod("GetResult", AllMembers, null, new[] { typeof(bool) }, null);
            if (getResult == null)
                return false;

            try
            {
                object result = getResult.Invoke(mass, new object[] { true });
                return TryExtractNumber(result, out value);
            }
            catch
            {
                return false;
            }
        }

        static bool TryOverwritePartMass(object target, double value)
        {
            if (target == null || target.GetType().FullName != "SFS.Parts.Part")
                return false;

            object mass = GetMemberValue(target.GetType(), target, "mass");
            if (mass == null)
                return false;

            foreach (Type argType in new[] { typeof(float), typeof(double) })
            {
                MethodInfo overwrite = mass.GetType().GetMethod("Overwrite", AllMembers, null, new[] { argType }, null);
                if (overwrite == null)
                    continue;

                try
                {
                    object converted = argType == typeof(float) ? (object)(float)value : value;
                    overwrite.Invoke(mass, new[] { converted });
                    return true;
                }
                catch
                {
                }
            }

            return false;
        }

        static bool TrySetPartMassByDensity(object part, double targetMass)
        {
            object[] massModules = GetMassModules(part);
            if (massModules.Length == 0)
                return false;

            double totalArea = 0d;
            foreach (object module in massModules)
            {
                if (TryReadModuleArea(module, out double area) && area > 0d)
                    totalArea += area;
            }

            if (totalArea <= 0d || double.IsNaN(totalArea) || double.IsInfinity(totalArea))
                return false;

            float density = (float)(targetMass / totalArea);
            foreach (object module in massModules)
            {
                // Set density and let the game recompute mass through its own RecalculateMass —
                // that keeps the part's mass, displayed values and physics in sync. Note this
                // floors the result at 0.01t (an engine limit we accept for reliability).
                TrySetMember(module, "density", density);
                InvokeNoArg(module, "RecalculateMass");
            }

            Debug.Log("[ReMass] Set total mass " + Format(targetMass) +
                      " using " + massModules.Length + " MassModule(s), total area " + Format(totalArea) +
                      ", density " + density.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        // Sets a SFS.Variables.Float_Reference's value directly (the game exposes set_Value; the
        // same setter RecalculateMass uses), bypassing any rounding/flooring wrappers.
        static bool TrySetFloatReferenceValue(object floatRef, float value)
        {
            if (floatRef == null)
                return false;

            try
            {
                MethodInfo setValue = floatRef.GetType().GetMethod("set_Value", AllMembers, null, new[] { typeof(float) }, null);
                if (setValue != null)
                {
                    setValue.Invoke(floatRef, new object[] { value });
                    return true;
                }
            }
            catch
            {
            }

            return TrySetMember(floatRef, "Value", value);
        }

        static object[] GetMassModules(object part)
        {
            ArrayList modules = new ArrayList();
            if (part == null)
                return new object[0];

            if (part.GetType().FullName == "SFS.Parts.Modules.MassModule")
                AddUnique(modules, part);

            if (part is Component component)
            {
                foreach (Component c in component.gameObject.GetComponents<Component>())
                    if (c != null && c.GetType().FullName == "SFS.Parts.Modules.MassModule")
                        AddUnique(modules, c);
            }

            object dict = GetMemberValue(part.GetType(), part, "modules");
            if (dict is IDictionary dictionary)
            {
                foreach (DictionaryEntry entry in dictionary)
                    AddMassModuleCandidate(modules, entry.Value);
            }

            foreach (MemberInfo member in part.GetType().GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("mass", StringComparison.OrdinalIgnoreCase) < 0 &&
                    member.Name.IndexOf("module", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                AddMassModuleCandidate(modules, GetMemberValue(member, part));
            }

            return modules.Cast<object>().ToArray();
        }

        static void AddMassModuleCandidate(ArrayList modules, object value)
        {
            if (value == null || value is string)
                return;

            if (value.GetType().FullName == "SFS.Parts.Modules.MassModule")
            {
                AddUnique(modules, value);
                return;
            }

            if (value is IEnumerable enumerable)
            {
                foreach (object item in enumerable)
                    AddMassModuleCandidate(modules, item);
            }
        }

        static bool TryReadModuleArea(object module, out double area)
        {
            area = 0d;
            if (module == null)
                return false;

            try
            {
                MethodInfo getArea = module.GetType().GetMethod("GetArea", AllMembers, null, Type.EmptyTypes, null);
                if (getArea == null)
                    return false;

                object result = getArea.Invoke(module, null);
                return TryExtractNumber(result, out area);
            }
            catch
            {
                return false;
            }
        }

        static bool TrySetMember(object target, string name, double value)
        {
            Type type = target.GetType();
            MemberInfo member = type.GetField(name, AllMembers) as MemberInfo ?? type.GetProperty(name, AllMembers);
            return member != null && TrySetMember(member, target, value);
        }

        static bool TrySetMember(MemberInfo member, object target, double value)
        {
            try
            {
                if (member is FieldInfo field)
                {
                    if (TryConvertNumber(value, field.FieldType, out object converted))
                    {
                        field.SetValue(target, converted);
                        return true;
                    }

                    object nested = field.GetValue(target);
                    return TrySetVariableLike(nested, value);
                }

                if (member is PropertyInfo property)
                {
                    if (property.GetIndexParameters().Length != 0)
                        return false;

                    if (property.CanWrite && TryConvertNumber(value, property.PropertyType, out object converted))
                    {
                        property.SetValue(target, converted, null);
                        return true;
                    }

                    if (property.CanRead)
                    {
                        object nested = property.GetValue(target, null);
                        return TrySetVariableLike(nested, value);
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        static bool TrySetVariableLike(object target, double value)
        {
            if (target == null)
                return false;

            foreach (Type argType in new[] { typeof(float), typeof(double) })
            {
                MethodInfo overwrite = target.GetType().GetMethod("Overwrite", AllMembers, null, new[] { argType }, null);
                if (overwrite == null)
                    continue;

                try
                {
                    object converted = argType == typeof(float) ? (object)(float)value : value;
                    overwrite.Invoke(target, new[] { converted });
                    return true;
                }
                catch
                {
                }
            }

            foreach (string name in new[] { "Value", "value", "Input", "input", "current", "Current", "data", "Data" })
            {
                if (TrySetMember(target, name, value))
                    return true;
            }

            foreach (MemberInfo member in target.GetType().GetMembers(AllMembers))
            {
                if (member.Name.IndexOf("value", StringComparison.OrdinalIgnoreCase) < 0 &&
                    member.Name.IndexOf("input", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (TrySetMember(member, target, value))
                    return true;
            }

            return false;
        }

        static bool TryExtractNumber(object value, out double number)
        {
            if (value == null)
            {
                number = 0d;
                return false;
            }

            Type type = value.GetType();
            if (IsPrimitiveNumber(type))
            {
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            }

            foreach (string name in new[] { "Value", "value", "Input", "input", "current", "Current" })
            {
                object nested = GetMemberValue(type, value, name);
                if (nested != null && TryExtractNumber(nested, out number))
                    return true;
            }

            MethodInfo getResult = type.GetMethod("GetResult", AllMembers, null, new[] { typeof(bool) }, null);
            if (getResult != null)
            {
                try
                {
                    object result = getResult.Invoke(value, new object[] { true });
                    if (result != null && TryExtractNumber(result, out number))
                        return true;
                }
                catch
                {
                }
            }

            number = 0d;
            return false;
        }

        static bool TryConvertNumber(double value, Type targetType, out object converted)
        {
            if (targetType == typeof(double))
            {
                converted = value;
                return true;
            }
            if (targetType == typeof(float))
            {
                converted = (float)value;
                return true;
            }
            if (targetType == typeof(int))
            {
                converted = (int)Math.Round(value);
                return true;
            }
            if (targetType == typeof(string))
            {
                converted = Format(value);
                return true;
            }

            converted = null;
            return false;
        }

        static bool IsPrimitiveNumber(Type type)
        {
            return type == typeof(double) || type == typeof(float) || type == typeof(int) ||
                   type == typeof(long) || type == typeof(short) || type == typeof(decimal);
        }

        static void RefreshMass(object part)
        {
            foreach (object target in GetMassTargets(part))
            {
                InvokeNoArg(target, "SyncVariables");
                InvokeNoArg(target, "UpdateMass");
                InvokeNoArg(target, "RecalculateMass");
                InvokeNoArg(target, "Recalculate");
                InvokeNoArg(target, "UpdateVariables");
            }

            MarkMassCalculatorsDirty();
        }

        static void MarkMassCalculatorsDirty()
        {
            Type calculatorType = FindType("SFS.Parts.Mass_Calculator");
            if (calculatorType == null)
                return;

            try
            {
                foreach (object calculator in UnityEngine.Object.FindObjectsOfType(calculatorType))
                {
                    InvokeNoArg(calculator, "MarkDirty");
                    InvokeNoArg(calculator, "Calculate");
                }
            }
            catch
            {
            }
        }

        static bool SaveBuildPersistent()
        {
            Type buildStateType = FindType("SFS.Builds.BuildState");
            if (buildStateType == null)
                return false;

            object buildState = GetMemberValue(buildStateType, null, "main");
            if (buildState == null)
                return false;

            bool called = false;

            try
            {
                MethodInfo updatePersistent = buildStateType.GetMethod("UpdatePersistent", AllMembers, null, new[] { typeof(bool) }, null);
                if (updatePersistent != null)
                {
                    updatePersistent.Invoke(buildState, new object[] { false });
                    Debug.Log("[ReMass] Queued BuildState.UpdatePersistent(false).");
                    called = true;
                }
            }
            catch (Exception ex)
            {
                Debug.Log("[ReMass] UpdatePersistent(false) failed: " + ex);
            }

            return called;
        }

        static void InvokeNoArg(object target, string name)
        {
            try
            {
                MethodInfo method = target.GetType().GetMethod(name, AllMembers, null, Type.EmptyTypes, null);
                method?.Invoke(target, null);
            }
            catch
            {
            }
        }

        static object GetMemberValue(Type type, object instance, string name)
        {
            if (type == null)
                return null;

            try
            {
                FieldInfo field = type.GetField(name, AllMembers);
                if (field != null)
                    return GetMemberValue(field, instance);

                PropertyInfo property = type.GetProperty(name, AllMembers);
                if (property != null)
                    return GetMemberValue(property, instance);

                MethodInfo method = type.GetMethod(name, AllMembers, null, Type.EmptyTypes, null);
                if (method != null)
                    return GetMemberValue(method, instance);
            }
            catch (AmbiguousMatchException)
            {
                // A derived type hides a base member of the same name (e.g. via `new`), so the
                // unqualified lookup across the whole hierarchy is ambiguous. Fall back to the
                // most-derived declaration instead of aborting the caller.
                for (Type current = type; current != null; current = current.BaseType)
                {
                    FieldInfo field = current.GetField(name, AllMembers | BindingFlags.DeclaredOnly);
                    if (field != null)
                        return GetMemberValue(field, instance);

                    PropertyInfo property = current.GetProperty(name, AllMembers | BindingFlags.DeclaredOnly);
                    if (property != null)
                        return GetMemberValue(property, instance);

                    MethodInfo method = current.GetMethod(name, AllMembers | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (method != null)
                        return GetMemberValue(method, instance);
                }
            }

            return null;
        }

        static object GetMemberValue(MemberInfo member, object instance)
        {
            try
            {
                if (member is FieldInfo field)
                    return field.GetValue(field.IsStatic ? null : instance);

                if (member is PropertyInfo property)
                {
                    if (property.GetIndexParameters().Length != 0)
                        return null;

                    MethodInfo getter = property.GetGetMethod(true);
                    if (getter == null)
                        return null;

                    return property.GetValue(getter.IsStatic ? null : instance, null);
                }

                if (member is MethodInfo method)
                {
                    if (method.GetParameters().Length != 0)
                        return null;

                    return method.Invoke(method.IsStatic ? null : instance, null);
                }
            }
            catch
            {
            }

            return null;
        }

        static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(fullName, false);
                if (type != null)
                    return type;
            }

            return null;
        }

        static string DescribePart(object part)
        {
            if (!IsUsablePart(part))
                return "none";

            try
            {
                if (part is Component component && component != null)
                {
                    GameObject go = component.gameObject;
                    string name = go != null ? go.name : part.GetType().Name;
                    return name + " (" + part.GetType().Name + ")";
                }

                return part.GetType().Name;
            }
            catch
            {
                return "none";
            }
        }

        static string Format(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
