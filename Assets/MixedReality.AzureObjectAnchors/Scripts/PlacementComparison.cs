// Manual placement vs automatic detection (Azure Object Anchors) on HoloLens 2.
//
// How a session works (the same steps are shown on the head-locked panel):
//   STEP 1  PLACE   App starts with automatic detection OFF and shows 6 manual chairs (green wireframe)
//                   in front of you. Grab them with your hand (pinch / grab, two hands to turn) and put
//                   each one exactly on a real chair. Chairs you do not need: put them ABOVE YOUR HEAD.
//                   Keyboard fine-tuning of the selected chair (orange):
//                     1-6 / Tab  select chair        Arrows  move 1 cm (Shift = 5 cm), relative to your view
//                     R / F      up / down 1 cm      Q / E   turn 1 deg (Shift = 5 deg)
//                     T          model lies on its side? cycle the model's up-axis (all chairs)
//                     N          next chair model (only if more than one chair model is loaded)
//   STEP 2  RUN     SPACE: the manual poses are saved and locked, detection restarts from a fresh scan.
//                   Walk around and look at every real chair. Each detection is matched to the nearest
//                   used manual chair and the position / rotation error is logged.
//                   ENTER: stop detection and save the run.
//   STEP 3  DONE    SPACE: another run with the same placement.   P: back to STEP 1 to re-place chairs.
//   Any time:       H hide/show the panel,  V hide/show the manual chairs (logging is not affected).
//
// "Used" chairs: a manual chair whose centre is below (head height - UnusedMarginBelowHead) when SPACE is
// pressed. Chairs above your head are ignored in matching and in the summary.
//
// Poses: a manual chair is the AOA model mesh drawn at a root transform, exactly like the AOA overlay
// (TrackedObject renders the same mesh at IObjectAnchorsServiceEventArgs.Location). So the manual root pose and
// the AOA Location are the same quantity ("model origin pose"); the "centre" is origin * model bounding-box
// centre, the same point as TrackedObject.LogicalCenter. All positions are Unity world coordinates of this app
// session (metres).
//
// Output: Device Portal > File explorer > LocalAppData > AOAMRTKApp_... > LocalState > PlacementComparison
//   summary_<session>.csv            one row per run and used chair: detection times and manual-vs-auto errors
//                                    (rewritten every 2 s while a run is going = auto-save)
//   manual_placements_<session>.csv  one row per run and chair (used or not): the manual pose at SPACE
//   detections_<session>.csv         every AOA detection during runs, with the chair it was matched to
//   events_<session>.csv             all key presses / AOA events,   headpose_<session>.csv  head pose (30 Hz)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.MixedReality.Toolkit.Input;
using Microsoft.MixedReality.Toolkit.UI;
using Microsoft.MixedReality.Toolkit.Utilities;
using UnityEngine;

namespace Microsoft.Azure.ObjectAnchors.Unity.Sample
{
    public class PlacementComparison : MonoBehaviour
    {
        [Header("Session")]
        [Tooltip("Free text written to every summary row, e.g. room / lux / notes.")]
        public string SessionNote = "";

        [Tooltip("Number of manual chairs shown at start.")]
        public int ChairCount = 6;

        [Tooltip("The manual chairs use the first loaded model whose file name contains this text (case-insensitive).")]
        public string TargetModelNameContains = "chair";

        [Header("Detection")]
        [Tooltip("Active observation = fresh depth scan per run (ignores the HoloLens room map). Same as DetectionBenchmark.")]
        public bool UseActiveObservation = true;

        [Tooltip("When a run starts, wait at most this long for an in-flight AOA query to finish before resuming.")]
        public float RestartWaitSeconds = 15f;

        [Tooltip("A detection is assigned to the nearest used manual chair if their centres are within this horizontal distance (m).")]
        public float MatchRadius = 0.8f;

        [Tooltip("Only match detections of the same model as the manual chairs.")]
        public bool MatchOnlyGhostModel = true;

        [Tooltip("A manual chair counts as NOT USED if its centre is higher than (head height - this) when SPACE is pressed.")]
        public float UnusedMarginBelowHead = 0.1f;

        [Header("Logging")]
        [Tooltip("summary.csv is rewritten this often (s) while a run is going.")]
        public float SummaryAutosaveInterval = 2f;

        [Tooltip("Head pose is written to headpose.csv at most this often (s).")]
        public float HeadPoseLogInterval = 1f / 30f;

        [Header("HUD")]
        public bool ShowHud = true;
        public Font HudFont;
        public Material HudMaterial;
        public Vector3 HudOffset = new Vector3(0f, 0.30f, 1.5f);

        [Header("Audio cues")]
        public bool PlayBeeps = true;

        // ------------------------------------------------------------------ clock
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        private static double Now => Clock.Elapsed.TotalSeconds;

        // ------------------------------------------------------------------ state
        private enum Phase { Loading, Placing, Running, Done }
        private Phase _phase = Phase.Loading;

        private enum ServiceEventType { Added, Updated, Removed }

        private struct ServiceEvent
        {
            public ServiceEventType Type;
            public double Time;
            public IObjectAnchorsServiceEventArgs Args;
        }

        private class Detection
        {
            public Guid InstanceId;
            public Guid ModelId;
            public bool HasPose;
            public Vector3 Origin;
            public Quaternion Rotation;
            public Vector3 Center;
            public float Coverage;
        }

        private class ManualChair
        {
            public int Index; // 1-based, as shown to the user
            public GameObject Root;
            public GameObject MeshObject;
            public Material Material;
            public ObjectManipulator Manipulator;
            public BoxCollider Collider;
            public TextMesh Label;
            public float Yaw;

            // frozen when a run starts
            public bool Used;
            public Vector3 RunOrigin;
            public Quaternion RunRotation;
            public Vector3 RunCenter;
            public float RunYaw;

            // results of the current run
            public double FirstInView;
            public float HeadDistAtFirstInView;
            public Detection First;
            public double DetectEventTime;
            public double OverlayShownTime;
            public float HeadDistAtDetection;
            public bool CenterInViewAtDetection;
            public Detection Latest;
            public int MatchCount;
            public int UpdateCount;
            public double RemovedTime;

            public void ResetRun()
            {
                FirstInView = -1;
                HeadDistAtFirstInView = float.NaN;
                First = null;
                DetectEventTime = -1;
                OverlayShownTime = -1;
                HeadDistAtDetection = float.NaN;
                CenterInViewAtDetection = false;
                Latest = null;
                MatchCount = 0;
                UpdateCount = 0;
                RemovedTime = -1;
            }
        }

        private readonly ConcurrentQueue<ServiceEvent> _events = new ConcurrentQueue<ServiceEvent>();
        private IObjectAnchorsService _service;
        private Camera _camera;
        private readonly Dictionary<Guid, string> _modelNames = new Dictionary<Guid, string>();

        // model used for the manual chairs
        private List<TrackableObjectData> _chairModels = new List<TrackableObjectData>();
        private int _modelIndex;
        private TrackableObjectData _model;
        private Vector3 _bbCenter;
        private Quaternion _bbOrientation = Quaternion.identity;
        private Vector3 _bbExtents = Vector3.one * 0.5f;
        private Material _ghostMaterialTemplate;

        // The model's "up" axis is assumed to be +Y. If the chair shows on its side, T cycles these.
        private static readonly Quaternion[] BaseOrientations =
        {
            Quaternion.identity, Quaternion.Euler(-90f, 0f, 0f), Quaternion.Euler(90f, 0f, 0f), Quaternion.Euler(0f, 0f, 90f), Quaternion.Euler(0f, 0f, -90f)
        };
        private int _baseIndex;
        private Quaternion BaseRotation => BaseOrientations[_baseIndex];

        private readonly List<ManualChair> _chairs = new List<ManualChair>();
        private int _selected; // 0-based
        private bool _chairsVisible = true;

        // run
        private int _run;
        private double _spaceTime = -1;
        private double _sessionResumeTime = -1;
        private double _runStopTime = -1;
        private bool _restarting;
        private int _restartQueryGeneration = -1;
        private readonly HashSet<Guid> _pendingNoPose = new HashSet<Guid>();
        private readonly Dictionary<Guid, ManualChair> _instanceToChair = new Dictionary<Guid, ManualChair>();
        private int _runDetections, _runUnmatched;
        private readonly List<string> _finishedSummaryRows = new List<string>();

        // logging
        private string _sessionId;
        private string _dir;
        private StreamWriter _placementCsv, _detectionCsv, _eventCsv, _poseCsv;
        private double _lastFlush, _lastSummary, _lastPoseLog = -1;
        private string _lastMessage = "";

        // HUD / audio
        private TextMesh _hud;
        private AudioSource _audio;
        private AudioClip _beepStart, _beepHigh, _beepLow;

        private const string SummaryHeader =
            "session,run,chair,model,outcome,instance," +
            "t_space,t_session_started,t_first_in_view,t_detect_event,t_overlay_shown,t_run_stop," +
            "detect_time_from_session_start_s,detect_time_from_first_in_view_s," +
            "head_dist_at_first_in_view_m,head_dist_at_detection_m,center_in_view_at_detection,surface_coverage," +
            "manual_center_x,manual_center_y,manual_center_z,auto_center_x,auto_center_y,auto_center_z," +
            "center_error_3d_m,center_error_horizontal_m,center_error_vertical_m,origin_error_3d_m," +
            "manual_yaw_deg,auto_yaw_deg,yaw_error_deg,auto_tilt_deg,rotation_error_deg," +
            "n_matched_detections,n_pose_updates,latest_center_error_3d_m,latest_center_error_horizontal_m,latest_yaw_error_deg," +
            "model_up_axis_option,note";

        // ================================================================== lifecycle
        private void Start()
        {
            _camera = Camera.main;
            _sessionId = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            _dir = Path.Combine(Application.persistentDataPath, "PlacementComparison");
            Directory.CreateDirectory(_dir);

            _placementCsv = OpenCsv("manual_placements",
                "session,run,chair,used,model,model_up_axis_option," +
                "origin_x,origin_y,origin_z,rot_x,rot_y,rot_z,rot_w,yaw_deg," +
                "center_x,center_y,center_z,head_x,head_y,head_z,head_dist_to_center_m,note");
            _detectionCsv = OpenCsv("detections",
                "session,run,t,source,instance,model," +
                "origin_x,origin_y,origin_z,rot_x,rot_y,rot_z,rot_w,center_x,center_y,center_z,yaw_deg,tilt_deg,surface_coverage," +
                "matched_chair,match_horizontal_dist_m,match_3d_dist_m,second_nearest_horizontal_m,first_for_chair,yaw_error_deg,center_in_view");
            _eventCsv = OpenCsv("events", "session,t,run,phase,event,instance,model,x,y,z,coverage,detail");
            _poseCsv = OpenCsv("headpose", "session,t,run,phase,x,y,z,qx,qy,qz,qw");
            WriteSummary();

            _service = ObjectAnchorsService.GetService();
            if (_service != null)
            {
                _service.ObjectAdded += (s, e) => _events.Enqueue(new ServiceEvent { Type = ServiceEventType.Added, Time = Now, Args = e });
                _service.ObjectUpdated += (s, e) => _events.Enqueue(new ServiceEvent { Type = ServiceEventType.Updated, Time = Now, Args = e });
                _service.ObjectRemoved += (s, e) => _events.Enqueue(new ServiceEvent { Type = ServiceEventType.Removed, Time = Now, Args = e });
            }
            else
            {
                Debug.LogError("[PlacementComparison] AOA service not available.");
            }

            CreateHud();
            CreateAudio();
            LogEvent("session_start", Guid.Empty, Guid.Empty, null, 0, $"dir={_dir}");
            Debug.Log($"[PlacementComparison] logging to {_dir}");
        }

        private void OnDestroy() => Shutdown();
        private void OnApplicationQuit() => Shutdown();

        private void OnApplicationPause(bool paused)
        {
            if (paused) SaveNow();
        }

        private void OnApplicationFocus(bool focus)
        {
            if (!focus) SaveNow();
        }

        private void Update()
        {
            if (_camera == null) _camera = Camera.main;
            double now = Now;

            if (_phase == Phase.Loading) TryFinishLoading();

            HandleKeys(now);
            ContinueSessionRestart(now);
            ProcessServiceEvents();
            if (_phase == Phase.Running && !_restarting)
            {
                TrackInView(now);
                TrackOverlays(now);
            }
            LogHeadPose(now);

            if (now - _lastFlush > 1.0)
            {
                FlushAll();
                _lastFlush = now;
            }
            if (_phase == Phase.Running && now - _lastSummary > SummaryAutosaveInterval)
            {
                WriteSummary();
                _lastSummary = now;
            }
        }

        private void LateUpdate()
        {
            if (_phase == Phase.Placing)
            {
                foreach (var c in _chairs) KeepUpright(c);
            }
            UpdateChairVisuals();
            UpdateHud();
        }

        // ================================================================== loading
        private void TryFinishLoading()
        {
            var tracker = ObjectTracker.Instance;
            if (tracker == null || tracker.QueryGeneration <= 0 || _camera == null) return; // models not loaded yet

            var loader = TrackableObjectDataLoader.Instance;
            _chairModels = loader.TrackableObjects
                .Where(d => d != null && d.ModelMesh != null && d.ModelMesh.vertexCount > 0 &&
                            (string.IsNullOrEmpty(TargetModelNameContains) ||
                             Path.GetFileNameWithoutExtension(d.ModelFilePath).IndexOf(TargetModelNameContains, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(d => Path.GetFileNameWithoutExtension(d.ModelFilePath), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (_chairModels.Count == 0)
            {
                _lastMessage = $"No model containing '{TargetModelNameContains}' is loaded.";
                return;
            }

            var renderer = tracker.TrackedObjectPrefab != null ? tracker.TrackedObjectPrefab.GetComponentInChildren<ModelMeshRenderer>(true) : null;
            _modelIndex = 0;
            SelectModel(_modelIndex, renderer);
            SpawnChairs();

            // Detection must be off while placing (the service starts paused; make sure).
            PauseService();
            _phase = Phase.Placing;
            LogEvent("placing_started", Guid.Empty, _model.ModelId, null, 0, $"model={ModelName(_model.ModelId)} models_available={_chairModels.Count}");
            Beep(_beepStart);
        }

        private void SelectModel(int index, ModelMeshRenderer prefabRenderer = null)
        {
            _model = _chairModels[index];
            var bb = _model.logicalBoundingBox;
            if (bb.HasValue)
            {
                _bbCenter = bb.Value.Center;
                _bbOrientation = bb.Value.Orientation;
                _bbExtents = bb.Value.Extents;
            }
            else
            {
                var b = _model.ModelMesh.bounds;
                _bbCenter = b.center;
                _bbOrientation = Quaternion.identity;
                _bbExtents = b.size;
            }

            if (prefabRenderer != null)
            {
                _ghostMaterialTemplate = _model.ModelMesh.GetTopology(0) == MeshTopology.Triangles ? prefabRenderer.MeshMaterial : prefabRenderer.PointCloudMaterial;
            }

            foreach (var c in _chairs) ApplyModel(c);
        }

        // ================================================================== manual chairs
        private void SpawnChairs()
        {
            Transform cam = _camera.transform;
            Vector3 fwd = cam.forward; fwd.y = 0;
            fwd = fwd.sqrMagnitude > 1e-4f ? fwd.normalized : Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, fwd);
            float yawFacingUser = Mathf.Atan2(-fwd.x, -fwd.z) * Mathf.Rad2Deg;

            for (int i = 0; i < ChairCount; i++)
            {
                int row = i / 3, col = i % 3;
                Vector3 center = cam.position + fwd * (1.8f + row * 1.0f) + right * ((col - 1) * 0.9f);
                center.y = cam.position.y - 0.9f;

                var chair = new ManualChair { Index = i + 1, Yaw = yawFacingUser };
                chair.ResetRun();
                chair.Root = new GameObject($"ManualChair {i + 1}");

                chair.MeshObject = new GameObject("Mesh");
                chair.MeshObject.transform.SetParent(chair.Root.transform, false);
                chair.MeshObject.AddComponent<MeshFilter>();
                chair.MeshObject.AddComponent<MeshRenderer>();

                var grab = new GameObject("Grab");
                grab.transform.SetParent(chair.Root.transform, false);
                chair.Collider = grab.AddComponent<BoxCollider>();
                grab.AddComponent<NearInteractionGrabbable>();

                chair.Manipulator = chair.Root.AddComponent<ObjectManipulator>();
                chair.Manipulator.TwoHandedManipulationType = TransformFlags.Move | TransformFlags.Rotate;
                int captured = i;
                chair.Manipulator.OnManipulationStarted.AddListener(_ => { _selected = captured; LogEvent("grab_start", Guid.Empty, Guid.Empty, null, 0, $"chair={captured + 1}"); });
                chair.Manipulator.OnManipulationEnded.AddListener(_ => LogEvent("grab_end", Guid.Empty, Guid.Empty, CenterOf(_chairs[captured]), 0, $"chair={captured + 1}"));

                var labelGo = new GameObject($"ManualChair {i + 1} label");
                chair.Label = labelGo.AddComponent<TextMesh>();
                chair.Label.anchor = TextAnchor.LowerCenter;
                chair.Label.alignment = TextAlignment.Center;
                chair.Label.characterSize = 0.006f;
                chair.Label.fontSize = 48;
                if (HudFont != null) chair.Label.font = HudFont;
                var lmr = labelGo.GetComponent<MeshRenderer>();
                if (HudMaterial != null) lmr.sharedMaterial = HudMaterial;
                else if (chair.Label.font != null) lmr.sharedMaterial = chair.Label.font.material;

                _chairs.Add(chair);
                ApplyModel(chair);
                SetPose(chair, center, yawFacingUser);
            }
            _selected = 0;
        }

        private void ApplyModel(ManualChair c)
        {
            c.MeshObject.GetComponent<MeshFilter>().sharedMesh = _model.ModelMesh;
            var mr = c.MeshObject.GetComponent<MeshRenderer>();
            if (c.Material != null) Destroy(c.Material);
            c.Material = null;
            if (_ghostMaterialTemplate != null)
            {
                c.Material = new Material(_ghostMaterialTemplate);
            }
            else
            {
                Shader shader = Shader.Find("Mixed Reality Toolkit/Standard") ?? Shader.Find("Standard");
                if (shader != null) c.Material = new Material(shader);
            }
            if (c.Material != null) mr.sharedMaterial = c.Material;

            var grab = c.Collider.transform;
            grab.localPosition = _bbCenter;
            grab.localRotation = _bbOrientation;
            c.Collider.size = new Vector3(Mathf.Max(0.05f, Mathf.Abs(_bbExtents.x)), Mathf.Max(0.05f, Mathf.Abs(_bbExtents.y)), Mathf.Max(0.05f, Mathf.Abs(_bbExtents.z)));
        }

        private Vector3 CenterOf(ManualChair c) => c.Root.transform.position + c.Root.transform.rotation * _bbCenter;

        // Places the chair so that its bounding-box centre is at 'center', turned 'yaw' degrees about world up.
        private void SetPose(ManualChair c, Vector3 center, float yaw)
        {
            c.Yaw = yaw;
            Quaternion rot = Quaternion.AngleAxis(yaw, Vector3.up) * BaseRotation;
            c.Root.transform.SetPositionAndRotation(center - rot * _bbCenter, rot);
        }

        // Hand manipulation may tilt the chair: keep only the rotation about world up (centre stays put).
        private void KeepUpright(ManualChair c)
        {
            float yaw = YawOf(c.Root.transform.rotation);
            if (float.IsNaN(yaw)) yaw = c.Yaw;
            Quaternion target = Quaternion.AngleAxis(yaw, Vector3.up) * BaseRotation;
            if (Quaternion.Angle(target, c.Root.transform.rotation) < 0.01f) { c.Yaw = yaw; return; }
            SetPose(c, CenterOf(c), yaw);
        }

        // Yaw (deg) of a pose about world up, using the model's horizontal forward axis.
        private float YawOf(Quaternion r)
        {
            Vector3 f = r * (Quaternion.Inverse(BaseRotation) * Vector3.forward);
            f.y = 0;
            if (f.sqrMagnitude < 1e-6f) return float.NaN;
            return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        }

        // Angle (deg) between the model's up axis and world up.
        private float TiltOf(Quaternion r) => Vector3.Angle(r * (Quaternion.Inverse(BaseRotation) * Vector3.up), Vector3.up);

        private bool IsUsedNow(ManualChair c)
        {
            return _camera == null || CenterOf(c).y < _camera.transform.position.y - UnusedMarginBelowHead;
        }

        private void SetChairsEditable(bool editable)
        {
            foreach (var c in _chairs)
            {
                if (c.Manipulator != null) c.Manipulator.enabled = editable;
                if (c.Collider != null) c.Collider.enabled = editable;
            }
        }

        // ================================================================== input
        private void HandleKeys(double now)
        {
            if (Input.GetKeyDown(KeyCode.H)) ShowHud = !ShowHud;
            if (Input.GetKeyDown(KeyCode.V)) { _chairsVisible = !_chairsVisible; LogEvent("chairs_visible", Guid.Empty, Guid.Empty, null, 0, _chairsVisible ? "1" : "0"); }

            switch (_phase)
            {
                case Phase.Loading:
                    if (Input.GetKeyDown(KeyCode.Space)) _lastMessage = "Still loading the chair model, please wait.";
                    break;

                case Phase.Placing:
                    HandlePlacementKeys();
                    if (Input.GetKeyDown(KeyCode.Space)) StartRun(now);
                    break;

                case Phase.Running:
                    if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) StopRun(now, "stopped_by_operator");
                    else if (Input.GetKeyDown(KeyCode.Space)) _lastMessage = "Detection is running. Press ENTER to stop it first.";
                    break;

                case Phase.Done:
                    if (Input.GetKeyDown(KeyCode.Space)) StartRun(now);
                    else if (Input.GetKeyDown(KeyCode.P)) BackToPlacing();
                    break;
            }
        }

        private void HandlePlacementKeys()
        {
            for (int i = 0; i < _chairs.Count && i < 9; i++)
            {
                if (Input.GetKeyDown(KeyCode.Alpha1 + i) || Input.GetKeyDown(KeyCode.Keypad1 + i)) _selected = i;
            }
            if (Input.GetKeyDown(KeyCode.Tab) && _chairs.Count > 0) _selected = (_selected + 1) % _chairs.Count;

            if (Input.GetKeyDown(KeyCode.T))
            {
                // Keep every chair's centre and yaw, change which model axis is "up".
                var centers = _chairs.Select(CenterOf).ToList();
                _baseIndex = (_baseIndex + 1) % BaseOrientations.Length;
                for (int i = 0; i < _chairs.Count; i++) SetPose(_chairs[i], centers[i], _chairs[i].Yaw);
                LogEvent("model_up_axis", Guid.Empty, Guid.Empty, null, 0, $"option={_baseIndex}");
            }

            if (Input.GetKeyDown(KeyCode.N) && _chairModels.Count > 1)
            {
                var centers = _chairs.Select(CenterOf).ToList();
                _modelIndex = (_modelIndex + 1) % _chairModels.Count;
                var tracker = ObjectTracker.Instance;
                SelectModel(_modelIndex, tracker != null && tracker.TrackedObjectPrefab != null ? tracker.TrackedObjectPrefab.GetComponentInChildren<ModelMeshRenderer>(true) : null);
                for (int i = 0; i < _chairs.Count; i++) SetPose(_chairs[i], centers[i], _chairs[i].Yaw);
                LogEvent("model_changed", Guid.Empty, _model.ModelId, null, 0, ModelName(_model.ModelId));
            }

            if (_chairs.Count == 0) return;
            var c = _chairs[_selected];
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float step = shift ? 0.05f : 0.01f;
            float turn = shift ? 5f : 1f;

            Vector3 fwd = _camera != null ? _camera.transform.forward : Vector3.forward; fwd.y = 0;
            fwd = fwd.sqrMagnitude > 1e-4f ? fwd.normalized : Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, fwd);

            Vector3 move = Vector3.zero;
            if (Input.GetKeyDown(KeyCode.UpArrow)) move += fwd * step;
            if (Input.GetKeyDown(KeyCode.DownArrow)) move -= fwd * step;
            if (Input.GetKeyDown(KeyCode.RightArrow)) move += right * step;
            if (Input.GetKeyDown(KeyCode.LeftArrow)) move -= right * step;
            if (Input.GetKeyDown(KeyCode.R)) move += Vector3.up * step;
            if (Input.GetKeyDown(KeyCode.F)) move -= Vector3.up * step;
            float dyaw = 0;
            if (Input.GetKeyDown(KeyCode.E)) dyaw += turn;
            if (Input.GetKeyDown(KeyCode.Q)) dyaw -= turn;

            if (move != Vector3.zero || dyaw != 0)
            {
                SetPose(c, CenterOf(c) + move, c.Yaw + dyaw);
            }
        }

        // ================================================================== runs
        private void StartRun(double now)
        {
            if (_service == null) { _lastMessage = "AOA service not available."; return; }

            // Decide used / not used and freeze the manual poses.
            Vector3 head = _camera.transform.position;
            int used = 0;
            foreach (var c in _chairs)
            {
                c.Used = IsUsedNow(c);
                if (c.Used) used++;
            }
            if (used == 0)
            {
                _lastMessage = "No chair is used: put at least one chair on a real chair (below your head).";
                Beep(_beepLow);
                return;
            }

            _run++;
            _spaceTime = now;
            _sessionResumeTime = -1;
            _runStopTime = -1;
            _runDetections = _runUnmatched = 0;
            _instanceToChair.Clear();
            _pendingNoPose.Clear();
            SetChairsEditable(false);

            foreach (var c in _chairs)
            {
                c.ResetRun();
                c.RunOrigin = c.Root.transform.position;
                c.RunRotation = c.Root.transform.rotation;
                c.RunCenter = CenterOf(c);
                c.RunYaw = YawOf(c.RunRotation);

                var sb = new StringBuilder();
                Append(sb, _sessionId, _run, c.Index, c.Used ? 1 : 0, ModelName(_model.ModelId), _baseIndex,
                    c.RunOrigin.x, c.RunOrigin.y, c.RunOrigin.z, c.RunRotation.x, c.RunRotation.y, c.RunRotation.z, c.RunRotation.w, c.RunYaw,
                    c.RunCenter.x, c.RunCenter.y, c.RunCenter.z, head.x, head.y, head.z, Vector3.Distance(head, c.RunCenter), SessionNote);
                WriteRow(_placementCsv, sb);
            }
            try { _placementCsv?.Flush(); } catch (ObjectDisposedException) { }

            // Restart detection from a fresh scan (same procedure as DetectionBenchmark):
            // pause, remove all instances, recreate the queries, resume once they exist and nothing is in flight.
            _restarting = true;
            PauseService();
            int cleared = ClearAllInstances();
            var tracker = ObjectTracker.Instance;
            _restartQueryGeneration = -1;
            if (tracker != null)
            {
                _restartQueryGeneration = tracker.QueryGeneration + 1;
                tracker.ObservationMode = UseActiveObservation ? ObjectObservationMode.Active : ObjectObservationMode.Ambient;
            }

            _phase = Phase.Running;
            _lastSummary = now;
            LogEvent("run_start", Guid.Empty, _model.ModelId, null, 0, $"used_chairs={used} cleared={cleared} observation={(UseActiveObservation ? "active" : "ambient")}");
            _lastMessage = "";
            Beep(_beepStart);
            WriteSummary();
        }

        private void ContinueSessionRestart(double now)
        {
            if (!_restarting || _service == null) return;
            var tracker = ObjectTracker.Instance;

            // Anything that finishes detecting while we restart belongs to the old session: drop it.
            ClearAllInstances();

            bool queryBusy = tracker != null && tracker.QueryActive;
            bool queriesPending = tracker != null && _restartQueryGeneration >= 0 && tracker.QueryGeneration < _restartQueryGeneration;
            if ((queryBusy || queriesPending) && now - _spaceTime < RestartWaitSeconds) return;

            try { _service.Resume(); }
            catch (Exception ex) { Debug.LogWarning($"[PlacementComparison] Resume failed: {ex.Message}"); return; }

            _restarting = false;
            _sessionResumeTime = now;
            LogEvent("detection_session_started", Guid.Empty, Guid.Empty, null, 0, $"waited={now - _spaceTime:F2}s");
        }

        private void StopRun(double now, string reason)
        {
            if (_phase != Phase.Running) return;
            _runStopTime = now;
            _restarting = false;
            PauseService();

            foreach (var c in _chairs.Where(ch => ch.Used))
            {
                _finishedSummaryRows.Add(SummaryRow(c, Outcome(c, now, true)));
            }
            int detected = _chairs.Count(ch => ch.Used && ch.First != null);
            int usedCount = _chairs.Count(ch => ch.Used);
            LogEvent("run_stop", Guid.Empty, Guid.Empty, null, 0, $"reason={reason} detected={detected}/{usedCount} detections={_runDetections} unmatched={_runUnmatched}");

            _phase = Phase.Done;
            WriteSummary();
            FlushAll();
            _lastMessage = $"Run {_run} saved: {detected} of {usedCount} chairs detected.";
            Beep(detected == usedCount ? _beepHigh : _beepLow);
        }

        private void BackToPlacing()
        {
            PauseService();
            SetChairsEditable(true);
            _phase = Phase.Placing;
            _lastMessage = "";
            LogEvent("placing_started", Guid.Empty, _model.ModelId, null, 0, "back_to_placing");
        }

        private void PauseService()
        {
            if (_service == null) return;
            try { if (_service.Status == ObjectAnchorsServiceStatus.Running) _service.Pause(); }
            catch (Exception ex) { Debug.LogWarning($"[PlacementComparison] Pause failed: {ex.Message}"); }
        }

        private int ClearAllInstances()
        {
            if (_service == null) return 0;
            var ids = new HashSet<Guid>();
            var tracker = ObjectTracker.Instance;
            if (tracker != null)
                foreach (var to in tracker.TrackedObjects.ToList())
                    if (to != null) ids.Add(to.TrackedObjectState.InstanceId);
            try { foreach (var r in _service.TrackingResults) ids.Add(r.InstanceId); }
            catch (Exception) { }

            int n = 0;
            foreach (var id in ids)
            {
                try { _service.RemoveObjectInstance(id); n++; }
                catch (Exception ex) { Debug.LogWarning($"[PlacementComparison] RemoveObjectInstance failed: {ex.Message}"); }
            }
            return n;
        }

        // ================================================================== AOA events
        private void ProcessServiceEvents()
        {
            while (_events.TryDequeue(out var ev))
            {
                var det = FromArgs(ev.Args);
                LogEventAt(ev.Time, "aoa_" + ev.Type.ToString().ToLowerInvariant(), det.InstanceId, det.ModelId,
                    det.HasPose ? (Vector3?)det.Center : null, det.Coverage, ModelName(det.ModelId));

                // Only detections made by this run's fresh session count.
                bool inRun = _phase == Phase.Running && !_restarting && _sessionResumeTime >= 0 && ev.Time >= _sessionResumeTime;
                if (!inRun) continue;

                switch (ev.Type)
                {
                    case ServiceEventType.Added:
                        if (det.HasPose) OnDetection(det, ev.Time, "added");
                        else _pendingNoPose.Add(det.InstanceId);
                        break;

                    case ServiceEventType.Updated:
                        if (_pendingNoPose.Contains(det.InstanceId))
                        {
                            if (det.HasPose)
                            {
                                _pendingNoPose.Remove(det.InstanceId);
                                OnDetection(det, ev.Time, "first_pose_on_update");
                            }
                        }
                        else if (det.HasPose && _instanceToChair.TryGetValue(det.InstanceId, out var chair))
                        {
                            chair.Latest = det;
                            chair.UpdateCount++;
                        }
                        break;

                    case ServiceEventType.Removed:
                        _pendingNoPose.Remove(det.InstanceId);
                        if (_instanceToChair.TryGetValue(det.InstanceId, out var removedChair) && removedChair.RemovedTime < 0)
                            removedChair.RemovedTime = ev.Time;
                        break;
                }
            }
        }

        private void OnDetection(Detection det, double t, string source)
        {
            _runDetections++;
            ManualChair best = null;
            float bestH = float.MaxValue, secondH = float.MaxValue;
            bool modelOk = !MatchOnlyGhostModel || det.ModelId == _model.ModelId;
            if (modelOk)
            {
                foreach (var c in _chairs.Where(ch => ch.Used))
                {
                    float h = HorizontalDistance(c.RunCenter, det.Center);
                    if (h < bestH) { secondH = bestH; bestH = h; best = c; }
                    else if (h < secondH) secondH = h;
                }
            }
            if (best != null && bestH > MatchRadius) best = null;

            Transform cam = _camera.transform;
            bool inView = PointInView(cam.position, cam.rotation, det.Center);
            bool firstForChair = false;
            float yawErr = float.NaN;

            if (best != null)
            {
                best.MatchCount++;
                yawErr = Mathf.DeltaAngle(best.RunYaw, YawOf(det.Rotation));
                if (best.First == null)
                {
                    firstForChair = true;
                    best.First = det;
                    best.Latest = det;
                    best.DetectEventTime = t;
                    best.HeadDistAtDetection = Vector3.Distance(cam.position, det.Center);
                    best.CenterInViewAtDetection = inView;
                    _instanceToChair[det.InstanceId] = best;
                    Beep(_beepHigh);
                }
            }
            else
            {
                _runUnmatched++;
            }

            var sb = new StringBuilder();
            Append(sb, _sessionId, _run, T(t), source, det.InstanceId, ModelName(det.ModelId),
                det.Origin.x, det.Origin.y, det.Origin.z, det.Rotation.x, det.Rotation.y, det.Rotation.z, det.Rotation.w,
                det.Center.x, det.Center.y, det.Center.z, YawOf(det.Rotation), TiltOf(det.Rotation), det.Coverage,
                best != null ? best.Index.ToString(CultureInfo.InvariantCulture) : "",
                best != null ? (object)bestH : "", best != null ? (object)Vector3.Distance(best.RunCenter, det.Center) : "",
                secondH < float.MaxValue ? (object)secondH : "", firstForChair ? 1 : 0, yawErr, inView ? 1 : 0);
            WriteRow(_detectionCsv, sb);
        }

        private Detection FromArgs(IObjectAnchorsServiceEventArgs e)
        {
            var d = new Detection { InstanceId = e.InstanceId, ModelId = e.ModelId };
            try { d.Coverage = e.SurfaceCoverage; } catch (Exception) { }
            ObjectAnchorsLocation? loc = null;
            try { loc = e.Location; } catch (Exception) { }
            if (loc.HasValue)
            {
                d.HasPose = true;
                d.Origin = loc.Value.Position;
                d.Rotation = loc.Value.Orientation;
                d.Center = d.Origin;
                ObjectAnchorsBoundingBox? bb = null;
                try { bb = _service?.GetModelBoundingBox(e.ModelId); } catch (Exception) { }
                if (bb.HasValue) d.Center = d.Origin + d.Rotation * bb.Value.Center;
            }
            return d;
        }

        // ================================================================== per-frame tracking
        private void TrackInView(double now)
        {
            if (_camera == null) return;
            Transform cam = _camera.transform;
            foreach (var c in _chairs)
            {
                if (!c.Used || c.FirstInView >= 0) continue;
                if (PointInView(cam.position, cam.rotation, c.RunCenter))
                {
                    c.FirstInView = now;
                    c.HeadDistAtFirstInView = Vector3.Distance(cam.position, c.RunCenter);
                    LogEvent("chair_first_in_view", Guid.Empty, Guid.Empty, c.RunCenter, 0, $"chair={c.Index}");
                }
            }
        }

        // The overlay is what the user sees: ObjectTracker creates it on the main thread a few frames after the event.
        private void TrackOverlays(double now)
        {
            var tracker = ObjectTracker.Instance;
            if (tracker == null) return;
            HashSet<Guid> shown = null;
            foreach (var c in _chairs)
            {
                if (c.First == null || c.OverlayShownTime >= 0) continue;
                if (shown == null)
                {
                    shown = new HashSet<Guid>();
                    foreach (var to in tracker.TrackedObjects)
                        if (to != null) shown.Add(to.TrackedObjectState.InstanceId);
                }
                if (shown.Contains(c.First.InstanceId))
                {
                    c.OverlayShownTime = now;
                    LogEvent("overlay_shown", c.First.InstanceId, c.First.ModelId, c.First.Center, 0, $"chair={c.Index}");
                }
            }
        }

        private bool PointInView(Vector3 headPos, Quaternion headRot, Vector3 point)
        {
            Vector3 local = Quaternion.Inverse(headRot) * (point - headPos);
            if (local.z <= 0.05f) return false;
            Matrix4x4 proj = _camera != null ? _camera.projectionMatrix : Matrix4x4.Perspective(30f, 1.5f, 0.1f, 100f);
            float tanHalfH = 1f / proj[0, 0];
            float tanHalfV = 1f / proj[1, 1];
            return Mathf.Abs(local.x / local.z) <= tanHalfH && Mathf.Abs(local.y / local.z) <= tanHalfV;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            Vector3 d = a - b; d.y = 0;
            return d.magnitude;
        }

        // ================================================================== summary
        private string Outcome(ManualChair c, double now, bool final)
        {
            if (c.First == null) return final ? "not_detected" : "searching";
            if (c.OverlayShownTime < 0) return final ? "detected_no_overlay" : "detected";
            return "detected";
        }

        private string SummaryRow(ManualChair c, string outcome)
        {
            var sb = new StringBuilder();
            var d = c.First;
            var l = c.Latest;
            double tDetect = c.OverlayShownTime >= 0 ? c.OverlayShownTime : c.DetectEventTime;
            double fromInView = (tDetect >= 0 && c.FirstInView >= 0 && c.FirstInView <= tDetect) ? tDetect - c.FirstInView : double.NaN;

            float e3 = float.NaN, eh = float.NaN, ev = float.NaN, eo = float.NaN, autoYaw = float.NaN, yawErr = float.NaN, tilt = float.NaN, rotErr = float.NaN;
            float le3 = float.NaN, leh = float.NaN, lyaw = float.NaN;
            if (d != null)
            {
                e3 = Vector3.Distance(c.RunCenter, d.Center);
                eh = HorizontalDistance(c.RunCenter, d.Center);
                ev = d.Center.y - c.RunCenter.y;
                eo = Vector3.Distance(c.RunOrigin, d.Origin);
                autoYaw = YawOf(d.Rotation);
                yawErr = Mathf.DeltaAngle(c.RunYaw, autoYaw);
                tilt = TiltOf(d.Rotation);
                rotErr = Quaternion.Angle(c.RunRotation, d.Rotation);
            }
            if (l != null)
            {
                le3 = Vector3.Distance(c.RunCenter, l.Center);
                leh = HorizontalDistance(c.RunCenter, l.Center);
                lyaw = Mathf.DeltaAngle(c.RunYaw, YawOf(l.Rotation));
            }

            Append(sb, _sessionId, _run, c.Index, ModelName(_model.ModelId), outcome, d != null ? d.InstanceId.ToString() : "",
                T(_spaceTime), T(_sessionResumeTime), T(c.FirstInView), T(c.DetectEventTime), T(c.OverlayShownTime), T(_runStopTime),
                (tDetect >= 0 && _sessionResumeTime >= 0) ? (object)(tDetect - _sessionResumeTime) : "", fromInView,
                c.HeadDistAtFirstInView, c.HeadDistAtDetection, d != null ? (c.CenterInViewAtDetection ? "1" : "0") : "", d != null ? (object)d.Coverage : "",
                c.RunCenter.x, c.RunCenter.y, c.RunCenter.z,
                d != null ? (object)d.Center.x : "", d != null ? (object)d.Center.y : "", d != null ? (object)d.Center.z : "",
                e3, eh, ev, eo, c.RunYaw, autoYaw, yawErr, tilt, rotErr,
                c.MatchCount, c.UpdateCount, le3, leh, lyaw, _baseIndex, SessionNote);
            return sb.ToString();
        }

        // Writes all finished runs plus the current run (if any) to summary_<session>.csv.
        private void WriteSummary()
        {
            if (string.IsNullOrEmpty(_dir)) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine(SummaryHeader);
                foreach (var row in _finishedSummaryRows) sb.AppendLine(row);
                if (_phase == Phase.Running)
                    foreach (var c in _chairs.Where(ch => ch.Used)) sb.AppendLine(SummaryRow(c, Outcome(c, Now, false)));
                File.WriteAllText(Path.Combine(_dir, $"summary_{_sessionId}.csv"), sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PlacementComparison] writing summary failed: {ex.Message}");
            }
        }

        // ================================================================== visuals
        private static readonly Color ColorUsed = new Color(0.2f, 1f, 0.3f, 1f);
        private static readonly Color ColorSelected = new Color(1f, 0.55f, 0f, 1f);
        private static readonly Color ColorUnused = new Color(0.55f, 0.55f, 0.55f, 1f);
        private static readonly Color ColorDetected = new Color(0.2f, 0.6f, 1f, 1f);

        private void UpdateChairVisuals()
        {
            if (_camera == null) return;
            Transform cam = _camera.transform;
            for (int i = 0; i < _chairs.Count; i++)
            {
                var c = _chairs[i];
                bool placing = _phase == Phase.Placing;
                bool used = placing ? IsUsedNow(c) : (_phase == Phase.Loading || c.Used);
                Color col = !used ? ColorUnused : (placing && i == _selected ? ColorSelected : (c.First != null && _phase != Phase.Placing ? ColorDetected : ColorUsed));
                SetColor(c.Material, col);
                c.MeshObject.SetActive(_chairsVisible);

                string text = $"{c.Index}";
                if (!used) text += " (not used)";
                else if (placing && i == _selected) text += " <selected>";
                else if (_phase == Phase.Running || _phase == Phase.Done)
                {
                    if (c.First != null) text += $" DETECTED, off by {Vector3.Distance(c.First.Center, c.RunCenter) * 100f:F0} cm";
                    else text += _phase == Phase.Running ? " searching" : " NOT detected";
                }
                c.Label.text = text;
                c.Label.color = col;
                c.Label.gameObject.SetActive(_chairsVisible);
                float halfSize = 0.5f * Mathf.Max(Mathf.Abs(_bbExtents.x), Mathf.Max(Mathf.Abs(_bbExtents.y), Mathf.Abs(_bbExtents.z)));
                Vector3 top = CenterOf(c) + Vector3.up * (halfSize + 0.12f);
                c.Label.transform.position = top;
                c.Label.transform.rotation = Quaternion.LookRotation(top - cam.position, Vector3.up);
            }
        }

        private static void SetColor(Material m, Color c)
        {
            if (m == null) return;
            if (m.HasProperty("_WireColor")) m.SetColor("_WireColor", c);
            if (m.HasProperty("_Color")) m.color = c;
        }

        private void UpdateHud()
        {
            if (_hud == null) return;
            _hud.gameObject.SetActive(ShowHud && _camera != null);
            if (!ShowHud || _camera == null) return;

            var t = _camera.transform;
            _hud.transform.position = t.position + t.rotation * HudOffset;
            _hud.transform.rotation = t.rotation;

            var sb = new StringBuilder();
            switch (_phase)
            {
                case Phase.Loading:
                    sb.AppendLine("MANUAL vs AUTOMATIC PLACEMENT");
                    sb.AppendLine("Loading the chair model, please wait...");
                    break;

                case Phase.Placing:
                {
                    int used = _chairs.Count(IsUsedNow);
                    sb.AppendLine("STEP 1 - PLACE THE CHAIRS   (automatic detection is OFF)");
                    sb.AppendLine("Grab a green chair with your hand and put it exactly on a real chair.");
                    sb.AppendLine("Two hands: turn it.  Chairs you do NOT need: put them ABOVE YOUR HEAD.");
                    sb.AppendLine($"Keyboard, selected chair = orange ({_selected + 1}):  1-6 select   arrows move 1 cm (Shift 5 cm)");
                    sb.AppendLine("R/F up/down   Q/E turn 1 deg (Shift 5)   T chair lies on its side? fix it");
                    if (_chairModels.Count > 1) sb.AppendLine($"N next chair model ({ModelName(_model.ModelId)})");
                    sb.AppendLine($"Used chairs: {used}   not used (above head): {_chairs.Count - used}");
                    sb.AppendLine(">> When all chairs are placed press SPACE to start automatic detection <<");
                    break;
                }

                case Phase.Running:
                {
                    if (_restarting)
                    {
                        sb.AppendLine($"STEP 2 - RUN {_run}: starting detection (fresh scan)...");
                    }
                    else
                    {
                        sb.AppendLine($"STEP 2 - RUN {_run}: AUTOMATIC DETECTION RUNNING   {Now - _sessionResumeTime:F0} s");
                        sb.AppendLine("Walk around and look at every real chair.");
                    }
                    AppendChairStatus(sb);
                    sb.AppendLine(">> Press ENTER to stop detection and save this run <<");
                    break;
                }

                case Phase.Done:
                    sb.AppendLine($"STEP 3 - RUN {_run} SAVED (detection is OFF)");
                    AppendChairStatus(sb);
                    sb.AppendLine("SPACE: run detection again with the same placement");
                    sb.AppendLine("P: go back to placing chairs");
                    break;
            }
            if (!string.IsNullOrEmpty(_lastMessage)) sb.AppendLine(_lastMessage);
            sb.Append("H hide this panel   V hide/show manual chairs");
            _hud.text = sb.ToString();
        }

        private void AppendChairStatus(StringBuilder sb)
        {
            foreach (var c in _chairs.Where(ch => ch.Used))
            {
                if (c.First != null)
                {
                    double tDetect = c.OverlayShownTime >= 0 ? c.OverlayShownTime : c.DetectEventTime;
                    float err = Vector3.Distance(c.First.Center, c.RunCenter) * 100f;
                    float yawErr = Mathf.DeltaAngle(c.RunYaw, YawOf(c.First.Rotation));
                    sb.AppendLine($"Chair {c.Index}: DETECTED after {tDetect - _sessionResumeTime:F1} s   off by {err:F0} cm, {yawErr:+0;-0} deg");
                }
                else
                {
                    sb.AppendLine($"Chair {c.Index}: {(c.FirstInView >= 0 ? "seen, not detected yet" : "not looked at yet")}");
                }
            }
        }

        // ================================================================== HUD / audio helpers
        private void CreateHud()
        {
            var go = new GameObject("PlacementComparison HUD");
            _hud = go.AddComponent<TextMesh>();
            _hud.anchor = TextAnchor.UpperCenter;
            _hud.alignment = TextAlignment.Center;
            _hud.characterSize = 0.0035f;
            _hud.fontSize = 48;
            _hud.color = new Color(0.4f, 1f, 0.6f, 1f);
            if (HudFont != null) _hud.font = HudFont;
            var mr = go.GetComponent<MeshRenderer>();
            if (HudMaterial != null) mr.sharedMaterial = HudMaterial;
            else if (_hud.font != null) mr.sharedMaterial = _hud.font.material;
        }

        private void CreateAudio()
        {
            _audio = gameObject.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 0f;
            _beepStart = MakeTone("start", 660f, 0.08f);
            _beepHigh = MakeTone("high", 1320f, 0.15f);
            _beepLow = MakeTone("low", 330f, 0.3f);
        }

        private static AudioClip MakeTone(string name, float freq, float seconds)
        {
            const int rate = 44100;
            int n = Mathf.CeilToInt(rate * seconds);
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                float env = Mathf.Min(1f, Mathf.Min(i, n - i) / (rate * 0.01f));
                data[i] = 0.4f * env * Mathf.Sin(2f * Mathf.PI * freq * i / rate);
            }
            var clip = AudioClip.Create(name, n, 1, rate, false);
            clip.SetData(data, 0);
            return clip;
        }

        private void Beep(AudioClip clip)
        {
            if (PlayBeeps && _audio != null && clip != null) _audio.PlayOneShot(clip);
        }

        // ================================================================== CSV helpers
        private string ModelName(Guid modelId)
        {
            if (modelId == Guid.Empty) return "";
            if (_modelNames.TryGetValue(modelId, out var name)) return name;
            var data = TrackableObjectDataLoader.Instance?.TrackableObjectDataFromId(modelId);
            if (data == null) return modelId.ToString();
            name = Path.GetFileNameWithoutExtension(data.ModelFilePath);
            _modelNames[modelId] = name;
            return name;
        }

        private void LogHeadPose(double now)
        {
            if (_camera == null || _poseCsv == null || now - _lastPoseLog < HeadPoseLogInterval) return;
            _lastPoseLog = now;
            var t = _camera.transform;
            var sb = new StringBuilder();
            Append(sb, _sessionId, T(now), _run, _phase.ToString(), t.position.x, t.position.y, t.position.z,
                t.rotation.x, t.rotation.y, t.rotation.z, t.rotation.w);
            WriteRow(_poseCsv, sb);
        }

        private void LogEvent(string evt, Guid instance, Guid model, Vector3? pos, float coverage, string detail)
            => LogEventAt(Now, evt, instance, model, pos, coverage, detail);

        private void LogEventAt(double t, string evt, Guid instance, Guid model, Vector3? pos, float coverage, string detail)
        {
            var sb = new StringBuilder();
            Append(sb, _sessionId, T(t), _run, _phase.ToString(), evt,
                instance == Guid.Empty ? "" : instance.ToString(), model == Guid.Empty ? "" : model.ToString(),
                pos.HasValue ? (object)pos.Value.x : "", pos.HasValue ? (object)pos.Value.y : "", pos.HasValue ? (object)pos.Value.z : "",
                coverage, detail);
            WriteRow(_eventCsv, sb);
        }

        private StreamWriter OpenCsv(string name, string header)
        {
            var w = new StreamWriter(Path.Combine(_dir, $"{name}_{_sessionId}.csv"), false, new UTF8Encoding(false));
            w.WriteLine(header);
            return w;
        }

        private static void WriteRow(StreamWriter w, StringBuilder sb)
        {
            if (w == null) return;
            try { w.WriteLine(sb.ToString()); } catch (ObjectDisposedException) { }
        }

        private static string T(double t) => t >= 0 ? t.ToString("F4", CultureInfo.InvariantCulture) : "";

        private static void Append(StringBuilder sb, params object[] values)
        {
            bool first = true;
            foreach (var v in values)
            {
                if (!first) sb.Append(',');
                first = false;
                string s;
                switch (v)
                {
                    case null: s = ""; break;
                    case float f: s = (float.IsNaN(f) || float.IsInfinity(f)) ? "" : f.ToString("F4", CultureInfo.InvariantCulture); break;
                    case double d: s = (double.IsNaN(d) || double.IsInfinity(d)) ? "" : d.ToString("F4", CultureInfo.InvariantCulture); break;
                    case IFormattable fm: s = fm.ToString(null, CultureInfo.InvariantCulture); break;
                    default: s = v.ToString(); break;
                }
                if (s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0) s = "\"" + s.Replace("\"", "\"\"") + "\"";
                sb.Append(s);
            }
        }

        private void FlushAll()
        {
            foreach (var w in new[] { _placementCsv, _detectionCsv, _eventCsv, _poseCsv })
            {
                try { w?.Flush(); } catch (ObjectDisposedException) { }
            }
        }

        private void SaveNow()
        {
            FlushAll();
            WriteSummary();
        }

        private bool _shutDown;
        private void Shutdown()
        {
            if (_shutDown) return;
            _shutDown = true;
            if (_phase == Phase.Running)
            {
                _runStopTime = Now;
                foreach (var c in _chairs.Where(ch => ch.Used)) _finishedSummaryRows.Add(SummaryRow(c, "interrupted_" + Outcome(c, Now, true)));
                _phase = Phase.Done;
                LogEvent("run_stop", Guid.Empty, Guid.Empty, null, 0, "reason=app_closed");
            }
            WriteSummary();
            foreach (var w in new[] { _placementCsv, _detectionCsv, _eventCsv, _poseCsv })
            {
                try { w?.Dispose(); } catch (Exception) { }
            }
            _placementCsv = _detectionCsv = _eventCsv = _poseCsv = null;
        }
    }
}
