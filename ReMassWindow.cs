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
using TMPro;
using UnityEngine;
using ModBuilder = SFS.UI.ModGUI.Builder;
using ModButton = SFS.UI.ModGUI.Button;
using ModLabel = SFS.UI.ModGUI.Label;
using ModTextInput = SFS.UI.ModGUI.TextInput;
using ModWindow = SFS.UI.ModGUI.Window;

namespace ReMass
{
    public class ReMassWindow : MonoBehaviour
    {
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        static ReMassWindow instance;

        static float blockInputUntil;

        // The "owner" tag stored in every mass record (PartId pid-records.tsv). It links saved
        // masses to this mod. Keep it stable once released, or existing mass records orphan.
        const string MassRecordOwner = "ReMass";
        const string MassRecordKey = "mass";

        bool visible = true;
        bool collapsed;
        float collapseT; // 0 = fully expanded, 1 = fully collapsed; animated toward the target.
        string massInput = "1";
        string status = "";
        object selectedPart;
        int lastAutoReadPartId = int.MinValue;
        bool editingInput;
        double lastMass;
        float nextSavedMassScan;
        bool forcedRestorePending;
        float forcedRestoreAt;
        float nextRuntimePartWatch;
        int lastRuntimePartSignature = int.MinValue;
        float nextUiBuild;
        GameObject uiRoot;
        ModWindow nativeWindow;
        RectTransform cardRect;
        RectTransform bodyRect;
        ModLabel targetText;
        ModLabel massLabel;
        ModLabel unitText;
        ModLabel statusText;
        ModLabel alertText;
        ModButton collapseButton;
        ModTextInput massField;
        static readonly Hashtable editedMassByPartId = new Hashtable();
        static readonly Hashtable restoredMassByPartId = new Hashtable();
        float nextBlueprintAddressScan;
        bool partIdMissing;
        float nextPartIdCheck;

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

            var host = new GameObject("ReMass_Window");
            DontDestroyOnLoad(host);
            instance = host.AddComponent<ReMassWindow>();
        }

        public static void ScheduleRestoreBurst(string reason)
        {
            if (instance != null)
                instance.ScheduleForcedRestore(reason);
        }

        void Awake()
        {
            PartIdBridge.Ensure();
            partIdMissing = !PartIdBridge.IsAvailable();
            TryBuildCardUi();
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
            if (uiRoot == null && Time.realtimeSinceStartup >= nextUiBuild)
            {
                nextUiBuild = Time.realtimeSinceStartup + 0.5f;
                TryBuildCardUi();
            }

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

            StepCollapseAnimation();

            UpdateTargetFromGameSelection();
            if (Time.realtimeSinceStartup >= nextPartIdCheck)
            {
                nextPartIdCheck = Time.realtimeSinceStartup + 2f;
                partIdMissing = !PartIdBridge.IsAvailable();
            }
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

        const float CardWidth = 330f;
        const float HeaderHeight = 52f;
        const float Pad = 18f;
        const float ExpandedHeight = 166f;
        const float CollapsedWidth = 216f;
        const float CollapseAnimDuration = 0.13f;

        void TryBuildCardUi()
        {
            try
            {
                BuildCardUi();
                Debug.Log("[ReMass] Floating window is using SFS ModGUI prefabs.");
            }
            catch (Exception exception)
            {
                if (uiRoot != null)
                    Destroy(uiRoot);
                uiRoot = null;
                nativeWindow = null;
                cardRect = null;
                Debug.LogWarning("[ReMass] SFS ModGUI is not ready yet: " + exception.Message);
            }
        }

        void BuildCardUi()
        {
            uiRoot = ModBuilder.CreateHolder(ModBuilder.SceneToAttach.BaseScene, "ReMass_UI");
            nativeWindow = ModBuilder.CreateWindow(uiRoot.transform, 0x524D4153, (int)CardWidth, (int)ExpandedHeight,
                -20, -20, true, true, 0.94f, "ReMass");

            cardRect = nativeWindow.rectTransform;
            cardRect.anchorMin = new Vector2(1f, 1f);
            cardRect.anchorMax = new Vector2(1f, 1f);
            cardRect.pivot = new Vector2(1f, 1f);
            cardRect.anchoredPosition = new Vector2(-20f, -20f);

            bodyRect = nativeWindow.ChildrenHolder as RectTransform;
            if (bodyRect == null)
                throw new InvalidOperationException("native window has no content holder");

            collapseButton = ModBuilder.CreateButton(cardRect, 38, 34, 0, 0, ToggleCollapse, "−");
            TextMeshProUGUI collapseText = collapseButton.gameObject.GetComponentInChildren<TextMeshProUGUI>();
            if (collapseText != null)
            {
                collapseText.enableAutoSizing = false;
                collapseText.fontSize = 24f;
            }
            PlaceTopRight(collapseButton.rectTransform, 8f, 8f, 38f, 34f);

            float innerW = CardWidth - Pad * 2f;

            targetText = CreateNativeLabel(bodyRect, "Select a part", 15f, TextAlignmentOptions.MidlineLeft);
            targetText.Color = new Color(0.82f, 0.82f, 0.82f, 1f);
            targetText.gameObject.name = "Target";
            Place(targetText.rectTransform, Pad, 8f, innerW, 28f);

            massLabel = CreateNativeLabel(bodyRect, "Mass", 15f, TextAlignmentOptions.MidlineLeft);
            massLabel.gameObject.name = "MassLabel";
            Place(massLabel.rectTransform, Pad, 43f, 54f, 42f);

            massField = ModBuilder.CreateTextInput(bodyRect, 190, 44, 0, 0, massInput, null);
            massField.gameObject.name = "MassInput";
            Place(massField.rectTransform, Pad + 60f, 42f, 190f, 44f);
            ConfigureInputField(massField.field);
            massField.field.onValueChanged.AddListener(value =>
            {
                massInput = value;
                editingInput = true;
            });
            massField.field.onEndEdit.AddListener(OnInputEndEdit);

            unitText = CreateNativeLabel(bodyRect, "t", 15f, TextAlignmentOptions.MidlineLeft);
            unitText.gameObject.name = "MassUnit";
            Place(unitText.rectTransform, Pad + 260f, 43f, 26f, 42f);

            statusText = CreateNativeLabel(bodyRect, "", 13f, TextAlignmentOptions.MidlineLeft);
            statusText.gameObject.name = "Status";
            Place(statusText.rectTransform, Pad, 94f, innerW, 24f);

            alertText = CreateNativeLabel(bodyRect, "", 18f, TextAlignmentOptions.Center);
            alertText.gameObject.name = "PartIdAlert";
            alertText.Color = new Color(1f, 0.52f, 0.42f, 1f);
            Place(alertText.rectTransform, Pad, 8f, innerW, 100f);
            alertText.Active = false;

            ApplyCollapsedState();
        }

        void ToggleCollapse()
        {
            collapsed = !collapsed;
            if (collapseButton != null)
                collapseButton.Text = collapsed ? "+" : "−";
            BlockGameInputFor(0.5f);
            // The size change animates in StepCollapseAnimation(); nothing snaps here.
        }

        // Snaps the card straight to its collapsed/expanded size. Used once at build so the
        // window doesn't play an open animation the moment the mod loads.
        void ApplyCollapsedState()
        {
            collapseT = collapsed ? 1f : 0f;
            if (collapseButton != null)
                collapseButton.Text = collapsed ? "+" : "−";
            ApplyCardSize();
        }

        // Eases the card size toward the current collapsed/expanded target a little each frame.
        void StepCollapseAnimation()
        {
            float target = collapsed ? 1f : 0f;
            if (Mathf.Approximately(collapseT, target))
                return;

            collapseT = Mathf.MoveTowards(collapseT, target, Time.unscaledDeltaTime / CollapseAnimDuration);
            ApplyCardSize();
        }

        void ApplyCardSize()
        {
            if (cardRect == null)
                return;

            float e = collapseT * collapseT * (3f - 2f * collapseT); // smoothstep for a softer feel
            nativeWindow.Size = new Vector2(
                Mathf.Lerp(CardWidth, CollapsedWidth, e),
                Mathf.Lerp(ExpandedHeight, HeaderHeight, e));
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

            UpdatePartIdAlert();
            if (partIdMissing)
                return;

            if (!IsUsablePart(selectedPart))
                selectedPart = null;

            if (selectedPart == null)
            {
                targetText.Text = "<color=#777>No part selected</color>";
                lastAutoReadPartId = int.MinValue;
            }
            else
            {
                bool haveMass = TryReadMass(selectedPart, out double currentMass, out _);
                if (haveMass)
                    lastMass = currentMass;

                string partName = DescribePart(selectedPart);
                targetText.Text = "<color=#ffffff>" + partName + "</color>";

                // Auto-populate the input field when the selection changes (but never overwrite
                // what the user is currently typing).
                if (!editingInput && haveMass && TryGetPartId(selectedPart, out int id) && id != lastAutoReadPartId)
                {
                    lastAutoReadPartId = id;
                    massInput = Format(currentMass);
                    if (massField != null && massField.Text != massInput)
                        massField.Text = massInput;
                }
            }

            // Status line stays empty normally (clean look); it only shows an amber message when
            // something goes wrong, e.g. an unparseable input.
            if (string.IsNullOrEmpty(status))
            {
                statusText.Text = "";
            }
            else
            {
                statusText.Text = status;
                statusText.Color = new Color(1f, 0.7f, 0.35f, 0.95f);
            }
        }

        // Shows the "PartId required" notice and hides the mass controls whenever PartId is not
        // installed (ReMass persists every mass through PartId, so the controls do nothing without
        // it); restores the normal controls once PartId is present again.
        void UpdatePartIdAlert()
        {
            bool missing = partIdMissing;

            if (alertText != null)
            {
                if (alertText.Active != missing)
                    alertText.Active = missing;
                if (missing)
                    alertText.Text = "<size=20><b>PartId required</b></size>\n<color=#c9c9c9>Install PartId to save data</color>";
            }

            SetActiveSafe(targetText != null ? targetText.gameObject : null, !missing);
            SetActiveSafe(massLabel != null ? massLabel.gameObject : null, !missing);
            SetActiveSafe(unitText != null ? unitText.gameObject : null, !missing);
            SetActiveSafe(statusText != null ? statusText.gameObject : null, !missing);
            SetActiveSafe(massField != null ? massField.gameObject : null, !missing);
        }

        static void SetActiveSafe(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active)
                go.SetActive(active);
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

        static ModLabel CreateNativeLabel(Transform parent, string value, float fontSize, TextAlignmentOptions alignment)
        {
            ModLabel label = ModBuilder.CreateLabel(parent, 100, 24, 0, 0, value);
            label.FontSize = fontSize;
            label.TextAlignment = alignment;
            return label;
        }

        static void ConfigureInputField(TMP_InputField input)
        {
            if (input == null)
                return;

            if (input.textComponent != null)
            {
                input.textComponent.enableAutoSizing = false;
                input.textComponent.fontSize = 16f;
            }

            TMP_Text placeholder = input.placeholder as TMP_Text;
            if (placeholder != null)
            {
                placeholder.enableAutoSizing = false;
                placeholder.fontSize = 16f;
                placeholder.text = "mass in tons";
            }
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

        static void PlaceTopRight(RectTransform rect, float right, float top, float width, float height)
        {
            rect.anchorMin = new Vector2(1f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 1f);
            rect.anchoredPosition = new Vector2(-right, -top);
            rect.sizeDelta = new Vector2(width, height);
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
                RefreshMass(targetPart);
                if (!TryReadMass(targetPart, out double appliedMass, out _) ||
                    Math.Abs(appliedMass - value) > 0.005d)
                {
                    status = "Part rejected mass";
                    Debug.Log("[ReMass] Mass verification failed. Requested " + Format(value) +
                              ", read back " + Format(appliedMass) + ". Nothing was saved.");
                    return;
                }

                lastMass = value;
                massInput = Format(value);
                if (massField != null && massField.Text != massInput)
                    massField.Text = massInput;
                RememberEditedMass(targetPart, value);
                PartIdBridge.EnsureBlueprintPids(true);
                WriteMassRecord(targetPart, value);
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
            bool wasPending = forcedRestorePending;

            // Restore once after the scene or runtime part list settles. WatchRuntimePartList
            // schedules another pass if SFS rebuilds the parts again, so a timed retry burst is
            // unnecessary and can fight scene initialization.
            forcedRestorePending = true;
            forcedRestoreAt = now + 0.15f;
            nextSavedMassScan = 0f;

            if (!wasPending)
                Debug.Log("[ReMass] Scheduled forced mass restore after " + reason + ".");
        }

        bool RunForcedRestoreIfNeeded()
        {
            float now = Time.realtimeSinceStartup;
            if (!forcedRestorePending)
                return false;

            if (now < forcedRestoreAt)
                return true;

            forcedRestorePending = false;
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

            var ids = new List<int>();
            foreach (object part in GetActualCraftParts())
            {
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

            foreach (object part in GetActualCraftParts())
            {
                if (!TryReadMassRecord(part, out double savedMass))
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
                    bool verified = TryReadMass(part, out double verifiedMass, out _) &&
                                    Math.Abs(verifiedMass - savedMass) <= 0.005d;

                    if (haveId)
                    {
                        bool firstTime = !(restoredMassByPartId[id] is double);
                        // Remember the attempt even if the part rejects the value. This prevents
                        // a bad or obsolete record from being retried every half second. A rebuilt
                        // runtime part receives a new instance id and gets one fresh attempt.
                        restoredMassByPartId[id] = savedMass;
                        if (verified && (firstTime || needsRestore))
                        {
                            Debug.Log("[ReMass] Restored saved mass " + Format(savedMass) +
                                      " via " + target + ", verified " + Format(verifiedMass) + ".");
                        }
                        else if (!verified && firstTime)
                        {
                            Debug.Log("[ReMass] Saved mass " + Format(savedMass) +
                                      " was rejected by the runtime part; read back " +
                                      Format(verifiedMass) + ". Restore will not be retried on this instance.");
                        }
                    }
                }
            }
        }

        static object[] GetActualCraftParts()
        {
            var result = new List<object>();
            var instanceIds = new HashSet<int>();

            // Build parts are taken from SFS's real build holders. Part-pack catalog prefabs are
            // also live Part objects, but they are not members of these holders and must never be
            // assigned a pid or considered for mass restore.
            TryAddBuildHolderParts(result, instanceIds);

            // Flight parts are the Part objects owned by an instantiated Rocket. This excludes
            // catalog/thumbnail prefabs while still finding rebuilt parts after launch or revert.
            Type partType = FindType("SFS.Parts.Part");
            if (partType != null)
            {
                try
                {
                    foreach (object part in UnityEngine.Object.FindObjectsOfType(partType))
                    {
                        if (!IsUsablePart(part))
                            continue;

                        object rocket = GetMemberValue(part.GetType(), part, "Rocket");
                        if (IsAliveUnityObject(rocket))
                            AddUniquePart(result, instanceIds, part);
                    }
                }
                catch
                {
                }
            }

            return result.ToArray();
        }

        static void TryAddBuildHolderParts(List<object> result, HashSet<int> instanceIds)
        {
            Type buildManagerType = FindType("SFS.Builds.BuildManager");
            if (buildManagerType == null)
                return;

            object manager = GetMemberValue(buildManagerType, null, "main");
            if (!IsAliveUnityObject(manager))
                return;

            object buildGrid = GetMemberValue(manager.GetType(), manager, "buildGrid");
            if (buildGrid != null)
            {
                AddGridParts(GetMemberValue(buildGrid.GetType(), buildGrid, "activeGrid"), result, instanceIds);
                AddGridParts(GetMemberValue(buildGrid.GetType(), buildGrid, "inactiveGrid"), result, instanceIds);
            }

            object holdGrid = GetMemberValue(manager.GetType(), manager, "holdGrid");
            object nestedHoldGrid = holdGrid == null ? null : GetMemberValue(holdGrid.GetType(), holdGrid, "holdGrid");
            AddGridParts(nestedHoldGrid, result, instanceIds);
        }

        static void AddGridParts(object grid, List<object> result, HashSet<int> instanceIds)
        {
            if (grid == null)
                return;

            object holder = GetMemberValue(grid.GetType(), grid, "partsHolder");
            if (holder == null)
                return;

            try
            {
                MethodInfo getArray = holder.GetType().GetMethod("GetArray", AllMembers, null, Type.EmptyTypes, null);
                if (!(getArray?.Invoke(holder, null) is Array parts))
                    return;

                foreach (object part in parts)
                    AddUniquePart(result, instanceIds, part);
            }
            catch
            {
            }
        }

        static void AddUniquePart(List<object> result, HashSet<int> instanceIds, object part)
        {
            if (!IsUsablePart(part) || !(part is UnityEngine.Object unityPart))
                return;

            int id = unityPart.GetInstanceID();
            if (instanceIds.Add(id))
                result.Add(part);
        }

        static bool IsAliveUnityObject(object value)
        {
            if (value == null)
                return false;

            if (value is UnityEngine.Object unityObject)
                return unityObject != null;

            return true;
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

        static bool WriteMassRecord(object part, double mass)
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

        static bool TryReadMassRecord(object part, out double mass)
        {
            mass = 0d;
            return PartIdBridge.TryGetDouble(part, MassRecordOwner, MassRecordKey, out mass);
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
            // TrySetPartMassByDensity already recalculates MassModules. Calling every method
            // containing "mass" on every component is unsafe for fixed-mass parts: their stock
            // RecalculateMass path overwrites Float_Reference.OverWrite and restores the original
            // mass. Only notify the craft calculators after the authoritative value was changed.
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
