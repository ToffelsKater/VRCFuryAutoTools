using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using VRC.Dynamics;
using VRC.SDKBase.Editor.BuildPipeline;
using Object = UnityEngine.Object;

namespace VRCFuryAutoTools {
    public static class ClippingFixerBuild {
        /// <summary>The check running now. Build hooks that change vertex counts or add the shrinks leave its build alone.</summary>
        internal static Job Running;

        private const int StepsPerPose = 3;

        /// <summary>"AT Shrink" and the mesh's name, after the fixer's object name unless the mesh's name already starts with it.</summary>
        public static string ShrinkName(ClippingFixer c, Renderer piece) =>
            "AT Shrink " + (piece.name.StartsWith(c.name, StringComparison.OrdinalIgnoreCase) ? piece.name : c.name + " " + piece.name);

        public static List<SkinnedMeshRenderer> Bodies(ClippingFixer c) => OutfitFitterBuild.Bodies(c, c.bodies);

        public static List<Renderer> Pieces(ClippingFixer c, List<SkinnedMeshRenderer> bodies) =>
            c.GetComponentsInChildren<Renderer>(true)
                .Where(r => r is SkinnedMeshRenderer s ? s.sharedMesh != null : r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var f) && f.sharedMesh != null)
                .Where(r => !bodies.Contains(r as SkinnedMeshRenderer))
                .ToList();

        internal static bool Fresh(ClippingFixer.Shrink s) =>
            s.piece != null && s.body != null && s.body.sharedMesh != null && s.body.sharedMesh.vertexCount == s.bodyVertexCount;

        /// <summary>True if the Automatic Outfit Toggle Creator makes a toggle for this mesh.</summary>
        internal static bool HasAutoToggle(Renderer piece) =>
            piece.GetComponentsInParent<AutoOutfitToggles>(true).Any(t => AutoOutfitTogglesPlan.Plan(t).Any(p => p.renderer == piece));

        /// <summary>The body blendshapes a toggle for this mesh turns on.</summary>
        internal static IEnumerable<(SkinnedMeshRenderer body, string name)> ShrinksFor(Renderer piece) =>
            Running != null ? Enumerable.Empty<(SkinnedMeshRenderer, string)>()
                : piece.GetComponentsInParent<ClippingFixer>(true).SelectMany(c => c.shrinks
                    .Where(s => s.piece == piece && s.vertices.Length > 0 && Fresh(s)).Select(s => (s.body, ShrinkName(c, piece))));

        /// <summary>
        /// Builds a copy of the avatar like an upload does, poses it and records the shrinks on the component.
        /// A note when nothing needs a shrink or something limits the result, or an error.
        /// </summary>
        public static (string message, MessageType type) Analyze(ClippingFixer c) {
            var root = ZeroWeightBoneAnalysis.AvatarRoot(c);
            if (root == c.gameObject) return ("Put this on the outfit, not on the avatar.", MessageType.Error);
            var animator = root.GetComponent<Animator>();
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman) return ("The avatar needs a humanoid rig.", MessageType.Error);
            var bodies = Bodies(c);
            if (bodies.Count == 0) return ("No body mesh found. Drag the avatar's body into Bodies.", MessageType.Error);
            var pieces = Pieces(c, bodies);
            if (pieces.Count == 0) return ("No meshes found under this object.", MessageType.Error);

            Running = new Job { fixer = c, bodies = bodies, pieces = pieces };
            try {
                var built = BuildPerformanceWindow.OnBuiltCopy(root, clone => true, Running.Map);
                if (Running.error != null) return (Running.error, MessageType.Error);
                if (!built) return ("A build hook stopped the build. The console says why.", MessageType.Error);
                if (Running.result == null) return ("The check did not run in the build.", MessageType.Error);
                Undo.RecordObject(c, "Find movement clipping");
                c.shrinks = Running.result;
                EditorUtility.SetDirty(c);
                if (Running.constrained.Count > 0)
                    return ($"Constraints move some bones of {string.Join(", ", Running.constrained)}, and constraints stay still while the check "
                        + "poses the avatar. The result can show clipping that isn't there, or miss some.", MessageType.Warning);
                if (Running.result.Count > 0) return (null, MessageType.None);
                return (Running.covering == 0 ? "No outfit mesh covers the body closely enough to check. Raise Cover Distance if it should."
                    : "No clipping found in any pose, so the body stays as it is.", MessageType.Info);
            } catch (Exception e) {
                Debug.LogException(e);
                return ("The build failed: " + e.Message, MessageType.Error);
            } finally {
                Running = null;
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>One run of the check: maps the original meshes to the built copy and does the posing in the build.</summary>
        internal class Job {
            public ClippingFixer fixer;
            public List<SkinnedMeshRenderer> bodies;
            public List<Renderer> pieces;
            public GameObject clone;
            public List<ClippingFixer.Shrink> result;
            public string error;
            public int covering; // outfit meshes that cover some of the body
            public readonly List<string> constrained = new List<string>(); // meshes with bones that constraints move
            private readonly Dictionary<Transform, Transform> toClone = new Dictionary<Transform, Transform>();

            /// <summary>Before the build: the copy is still exactly the original, so objects pair up in hierarchy order.</summary>
            public void Map(GameObject copy) {
                clone = copy;
                var original = ZeroWeightBoneAnalysis.AvatarRoot(fixer).GetComponentsInChildren<Transform>(true);
                var copied = copy.GetComponentsInChildren<Transform>(true);
                for (var i = 0; i < original.Length && i < copied.Length; i++) toClone[original[i]] = copied[i];
            }

            private T CloneOf<T>(T r) where T : Renderer =>
                toClone.TryGetValue(r.transform, out var t) && t != null && t.TryGetComponent<T>(out var c) ? c : null;

            public void Run() {
                try {
                    Sweep();
                } catch (OperationCanceledException) {
                    error = "Stopped.";
                } catch (Exception e) {
                    Debug.LogException(e);
                    error = "The check failed: " + e.Message;
                }
            }

            private void Sweep() {
                var root = clone.transform;
                var animator = clone.GetComponent<Animator>();
                var toOriginal = new Dictionary<Renderer, Renderer>();
                var cloneBodies = new List<SkinnedMeshRenderer>();
                foreach (var b in bodies) {
                    var cb = CloneOf(b);
                    if (cb == null || cb.sharedMesh == null || cb.sharedMesh.vertexCount != b.sharedMesh.vertexCount) {
                        error = $"Another build tool removes or rebuilds '{b.name}', so it can't get a shrink.";
                        return;
                    }
                    cloneBodies.Add(cb);
                    toOriginal[cb] = b;
                }
                var clonePieces = new List<Renderer>();
                foreach (var p in pieces) {
                    var cp = CloneOf(p);
                    if (cp == null) continue; // merged away or deleted by a build tool
                    clonePieces.Add(cp);
                    toOriginal[cp] = p;
                }
                // constraints only move in the editor's update, which doesn't come while the check runs
                var driven = new HashSet<Transform>(clone.GetComponentsInChildren<VRCConstraintBase>(true).Select(k => k.transform)
                    .Concat(clone.GetComponentsInChildren<IConstraint>(true).Select(k => ((Component)k).transform)));
                foreach (var r in cloneBodies.Cast<Renderer>().Concat(clonePieces).OfType<SkinnedMeshRenderer>())
                    if (r.bones.Any(b => b != null && Ancestors(b).Any(driven.Contains))) constrained.Add(toOriginal[r].name);
                // every mesh shows, so outfit parts that start hidden behind a toggle are checked too
                foreach (var r in cloneBodies.Cast<Renderer>().Concat(clonePieces)) {
                    r.enabled = true;
                    for (var t = r.transform; t != null; t = t.parent) t.gameObject.SetActive(true);
                }

                var rest = root.GetComponentsInChildren<Transform>(true).Select(t => (t, t.localPosition, t.localRotation, t.localScale)).ToList();
                void Restore() {
                    foreach (var (t, p, r, s) in rest) {
                        if (t == null) continue;
                        t.localPosition = p;
                        t.localRotation = r;
                        t.localScale = s;
                    }
                }

                using (var sweep = ClippingSweep.Create(cloneBodies, clonePieces, fixer.coverDistance, fixer.margin)) {
                    covering = sweep.PieceCount;
                    if (covering == 0) {
                        result = new List<ClippingFixer.Shrink>();
                        return;
                    }
                    var handler = new HumanPoseHandler(animator.avatar, root);
                    try {
                        var restPose = new HumanPose();
                        handler.GetHumanPose(ref restPose);
                        sweep.Measure("rest pose");
                        var poses = Poses(handler, restPose, root, animator);
                        Restore();
                        MeasurePoses(sweep, handler, restPose, poses, "Finding clipping");
                        var shrinks = sweep.Shrinks(fixer.extraShrink);

                        Restore();
                        sweep.ApplyShrinks(shrinks);
                        sweep.Measure("rest pose");
                        MeasurePoses(sweep, handler, restPose, poses, "Checking the shrink");
                        sweep.CountAfter(shrinks);
                        Restore();

                        foreach (var s in shrinks) {
                            s.piece = toOriginal[s.piece];
                            s.body = (SkinnedMeshRenderer)toOriginal[s.body];
                        }
                        result = shrinks;
                    } finally {
                        handler.Dispose();
                    }
                }
            }

            private static IEnumerable<Transform> Ancestors(Transform t) {
                for (; t != null; t = t.parent) yield return t;
            }

            private static void MeasurePoses(ClippingSweep sweep, HumanPoseHandler handler, HumanPose rest, List<(string name, float[] muscles)> poses, string title) {
                for (var i = 0; i < poses.Count; i++) {
                    if (EditorUtility.DisplayCancelableProgressBar(title, poses[i].name, (float)i / poses.Count)) throw new OperationCanceledException();
                    for (var step = 1; step <= StepsPerPose; step++) {
                        var m = new float[rest.muscles.Length];
                        for (var j = 0; j < m.Length; j++) m[j] = Mathf.Lerp(rest.muscles[j], poses[i].muscles[j], (float)step / StepsPerPose);
                        Apply(handler, rest, m);
                        sweep.Measure(poses[i].name);
                    }
                }
            }
        }

        private static void Apply(HumanPoseHandler handler, HumanPose rest, float[] muscles) {
            var pose = new HumanPose { bodyPosition = rest.bodyPosition, bodyRotation = rest.bodyRotation, muscles = muscles };
            handler.SetHumanPose(ref pose);
        }

        private static int Muscle(string name) {
            var i = Array.IndexOf(HumanTrait.MuscleName, name);
            if (i < 0) throw new Exception($"Unity has no muscle named '{name}'.");
            return i;
        }

        /// <summary>
        /// The poses the avatar is checked in, as full muscle sets. Each joint turns until it reaches an angle measured on this
        /// avatar (upper arm 70° above level, elbow bent 125°, ...), so the poses are the same on every rig and stay within what a
        /// body can do. Angles are measured from the body part a joint hangs from (legs and spine from the hips, arms from the
        /// chest): Unity keeps the body's center still, so bending the spine also tips the hips. Unity's muscles are mirrored, so
        /// a value found on the left side does the same on the right.
        /// </summary>
        private static List<(string name, float[] muscles)> Poses(HumanPoseHandler handler, HumanPose rest, Transform root, Animator animator) {
            Transform Bone(HumanBodyBones b) {
                var t = animator.GetBoneTransform(b);
                if (t == null) throw new Exception($"The humanoid rig has no {b} bone.");
                return t;
            }
            Transform shoulder = Bone(HumanBodyBones.LeftUpperArm), elbow = Bone(HumanBodyBones.LeftLowerArm), hand = Bone(HumanBodyBones.LeftHand),
                otherShoulder = Bone(HumanBodyBones.RightUpperArm), hips = Bone(HumanBodyBones.Hips), spine = Bone(HumanBodyBones.Spine),
                hip = Bone(HumanBodyBones.LeftUpperLeg),
                knee = Bone(HumanBodyBones.LeftLowerLeg), foot = Bone(HumanBodyBones.LeftFoot),
                neck = animator.GetBoneTransform(HumanBodyBones.Neck), clavicle = animator.GetBoneTransform(HumanBodyBones.LeftShoulder);
            if (neck == null) neck = Bone(HumanBodyBones.Head);
            var chest = (clavicle != null ? clavicle : shoulder).parent;

            Vector3 At(Transform t) => root.InverseTransformPoint(t.position);
            Vector3 Dir(Transform from, Transform to) => (At(to) - At(from)).normalized;
            // the avatar's own directions: up along its root, left from its shoulders
            var up = Vector3.up;
            var left = Vector3.ProjectOnPlane(At(shoulder) - At(otherShoulder), up).normalized;
            var forward = Vector3.Cross(-left, up);
            Quaternion Rot(Transform t) => Quaternion.Inverse(root.rotation) * t.rotation;
            var restRot = new Dictionary<Transform, Quaternion> { [hips] = Rot(hips), [chest] = Rot(chest) };
            // a direction as the body part sees it: as if the part were back in the scene's pose
            Vector3 From(Transform part, Vector3 d) => restRot[part] * (Quaternion.Inverse(Rot(part)) * d);
            // degrees from zero towards toward, in the plane of the two
            float Angle(Vector3 d, Vector3 zero, Vector3 toward) => Mathf.Atan2(Vector3.Dot(d, toward), Vector3.Dot(d, zero)) * Mathf.Rad2Deg;
            float ArmRaise() => Angle(From(chest, Dir(shoulder, elbow)), left, up);        // 0 level, 90 straight up
            float ArmForward() => Angle(From(chest, Dir(shoulder, elbow)), left, forward); // 0 out to the side, 90 straight ahead
            float ElbowBend() => Vector3.Angle(Dir(shoulder, elbow), Dir(elbow, hand));
            float ShoulderRaise() => Angle(From(chest, Dir(clavicle, shoulder)), left, up);
            float TorsoForward() => Angle(From(hips, Dir(spine, neck)), up, forward);
            float TorsoRight() => Angle(From(hips, Dir(spine, neck)), up, -left);
            float TorsoTurnRight() => Angle(Vector3.ProjectOnPlane(From(hips, At(shoulder) - At(otherShoulder)), up), left, forward); // left shoulder forward
            float LegForward() => Angle(From(hips, Dir(hip, knee)), -up, forward);         // 0 straight down, 90 thigh level
            float LegOut() => Angle(From(hips, Dir(hip, knee)), -up, left);
            float KneeBend() => Vector3.Angle(Dir(hip, knee), Dir(knee, foot));
            // still in the scene's own pose here
            float torso = TorsoForward(), lean = TorsoRight(), shrugFrom = clavicle != null ? ShoulderRaise() : 0;

            string[] Both(string m) => new[] { "Left " + m, "Right " + m };
            string[] Torso(string m) => new[] { "Spine " + m, "Chest " + m, "UpperChest " + m };
            string[] One(string m) => new[] { m };
            float[] With(params (string[] muscles, float value)[] set) {
                var m = (float[])rest.muscles.Clone();
                foreach (var (names, value) in set)
                    foreach (var n in names) m[Muscle(n)] = value;
                return m;
            }
            // the value for the muscles that turns the measure to the target from the rest pose, or the nearest end if out of reach
            float Solve(string[] muscles, Func<float> measure, float target) {
                float M(float t) {
                    Apply(handler, rest, With((muscles, t)));
                    return measure();
                }
                float lo = -1, hi = 1, mlo = M(lo), mhi = M(hi);
                if (mlo > mhi) (lo, hi, mlo, mhi) = (hi, lo, mhi, mlo);
                if (target <= mlo) return lo;
                if (target >= mhi) return hi;
                for (var i = 0; i < 16; i++) {
                    var mid = (lo + hi) / 2;
                    if (M(mid) < target) lo = mid;
                    else hi = mid;
                }
                return (lo + hi) / 2;
            }

            var thighStep = Solve(Both("Upper Leg Front-Back"), LegForward, 45);
            var thighBack = Solve(Both("Upper Leg Front-Back"), LegForward, -20);
            var kneeStep = Solve(Both("Lower Leg Stretch"), KneeBend, 30);
            var armsUp = new List<(string[], float)> { (Both("Arm Down-Up"), Solve(Both("Arm Down-Up"), ArmRaise, 70)) };
            var poses = new List<(string, float[])> {
                ("arms down", With((Both("Arm Down-Up"), Solve(Both("Arm Down-Up"), ArmRaise, -75)))),
                ("arms forward", With((Both("Arm Front-Back"), Solve(Both("Arm Front-Back"), ArmForward, 80)))),
                ("arms back", With((Both("Arm Front-Back"), Solve(Both("Arm Front-Back"), ArmForward, -35)))),
                ("elbows bent", With((Both("Arm Front-Back"), Solve(Both("Arm Front-Back"), ArmForward, 45)),
                    (Both("Forearm Stretch"), Solve(Both("Forearm Stretch"), ElbowBend, 125)))),
                ("bend forward", With((Torso("Front-Back"), Solve(Torso("Front-Back"), TorsoForward, torso + 30)),
                    (Both("Upper Leg Front-Back"), thighStep))),
                ("bend back", With((Torso("Front-Back"), Solve(Torso("Front-Back"), TorsoForward, torso - 25)))),
                ("lean left", With((Torso("Left-Right"), Solve(Torso("Left-Right"), TorsoRight, lean - 30)))),
                ("lean right", With((Torso("Left-Right"), Solve(Torso("Left-Right"), TorsoRight, lean + 30)))),
                ("twist left", With((Torso("Twist Left-Right"), Solve(Torso("Twist Left-Right"), TorsoTurnRight, -40)))),
                ("twist right", With((Torso("Twist Left-Right"), Solve(Torso("Twist Left-Right"), TorsoTurnRight, 40)))),
                ("sit", With((Both("Upper Leg Front-Back"), Solve(Both("Upper Leg Front-Back"), LegForward, 85)),
                    (Both("Lower Leg Stretch"), Solve(Both("Lower Leg Stretch"), KneeBend, 90)))),
                ("squat", With((Both("Upper Leg Front-Back"), Solve(Both("Upper Leg Front-Back"), LegForward, 115)),
                    (Both("Lower Leg Stretch"), Solve(Both("Lower Leg Stretch"), KneeBend, 130)),
                    (Torso("Front-Back"), Solve(Torso("Front-Back"), TorsoForward, torso + 20)))),
                ("step left leg forward", With((One("Left Upper Leg Front-Back"), thighStep), (One("Right Upper Leg Front-Back"), thighBack),
                    (One("Left Lower Leg Stretch"), kneeStep))),
                ("step right leg forward", With((One("Right Upper Leg Front-Back"), thighStep), (One("Left Upper Leg Front-Back"), thighBack),
                    (One("Right Lower Leg Stretch"), kneeStep))),
                ("legs apart", With((Both("Upper Leg In-Out"), Solve(Both("Upper Leg In-Out"), LegOut, 35)))),
            };
            if (clavicle != null) {
                var shrug = Solve(Both("Shoulder Down-Up"), ShoulderRaise, shrugFrom + 20);
                armsUp.Add((Both("Shoulder Down-Up"), shrug));
                poses.Add(("shoulders up", With((Both("Shoulder Down-Up"), shrug))));
            }
            poses.Insert(0, ("arms up", With(armsUp.ToArray())));
            return poses;
        }

        /// <summary>Adds each recorded shrink to a copy of its body mesh. Build only.</summary>
        public static void Apply(GameObject avatar) {
            var copies = new Dictionary<SkinnedMeshRenderer, (Mesh mesh, List<int> on)>();
            foreach (var c in avatar.GetComponentsInChildren<ClippingFixer>(true)) {
                foreach (var s in c.shrinks) {
                    if (s.piece == null || s.body == null || s.body.sharedMesh == null || s.vertices.Length == 0) continue;
                    if (!Fresh(s)) {
                        Debug.LogWarning($"[VRCFuryAutoTools] '{c.name}': '{s.body.name}' changed since clipping was found, so '{s.piece.name}' "
                            + "gets no shrink. Click Find clipping again.", c);
                        continue;
                    }
                    if (!copies.TryGetValue(s.body, out var copy)) {
                        var m = Object.Instantiate(s.body.sharedMesh);
                        m.name = s.body.sharedMesh.name;
                        copies[s.body] = copy = (m, new List<int>());
                    }
                    var name = ShrinkName(c, s.piece);
                    if (copy.mesh.GetBlendShapeIndex(name) >= 0) {
                        Debug.LogWarning($"[VRCFuryAutoTools] '{c.name}': two meshes would make the shrink '{name}', only the first is kept. Rename one.", c);
                        continue;
                    }
                    ClippingSweep.AddShrink(copy.mesh, s, name);
                    if (c.alwaysOn && !HasAutoToggle(s.piece) && s.piece.enabled && s.piece.gameObject.activeInHierarchy)
                        copy.on.Add(copy.mesh.blendShapeCount - 1);
                }
            }
            foreach (var kv in copies) {
                ClippingSweep.SwapMesh(kv.Key, kv.Value.mesh);
                foreach (var i in kv.Value.on) kv.Key.SetBlendShapeWeight(i, 100);
            }
        }

        /// <summary>What happens to one shrink, for the inspector.</summary>
        internal static (string text, bool problem) Describe(ClippingFixer c, ClippingFixer.Shrink s) {
            if (s.piece == null || s.body == null) return ("A mesh of this shrink is gone. Click Find clipping again.", true);
            if (!Fresh(s)) return ($"{s.piece.name}: '{s.body.name}' changed since. Click Find clipping again.", true);
            var others = s.clipped - s.thin;
            var lines = new List<string> {
                s.vertices.Length > 0 ? $"{s.piece.name}: {s.vertices.Length} vertices of {s.body.name} move in, up to {s.maxDepth * 1000:0} mm."
                    : $"{s.piece.name}: nothing on {s.body.name} moves in.",
                s.clipped == 0 ? "No clipping found in any pose."
                    : $"The body came out in {s.clipped} places (most in: {s.worstPose})."
                    + (s.thin > 0 ? $" {s.thin} of them would have to move in further than the body is thick there (a thin part like an ear or a fin, or a fold at a bent joint) and stay as they are." : "")
                    + (others == 0 ? "" : s.clippedAfter == 0 ? $" The shrink fixes {(s.thin > 0 ? $"the other {others}" : "all of them")}."
                        : $" {s.clippedAfter} of the {(s.thin > 0 ? "other " : "")}{others} still come out with the shrink."),
            };
            if (s.vertices.Length == 0) return (string.Join("\n", lines), false);
            var problem = false;
            if (HasAutoToggle(s.piece)) lines.Add("Turns on with its toggle from the Automatic Outfit Toggle Creator.");
            else if (c.alwaysOn) lines.Add(s.piece.enabled && s.piece.gameObject.activeInHierarchy ? "Always on." : "Off: the mesh starts hidden and has no toggle.");
            else {
                lines.Add($"Off: nothing toggles this mesh with its shrink. Add the blendshape '{ShrinkName(c, s.piece)}' on {s.body.name} to your own toggle, "
                    + "or tick Always On if the outfit is always worn.");
                problem = true;
            }
            return (string.Join("\n", lines), problem);
        }
    }

    /// <summary>
    /// Adds the shrinks to the body before VRCFury (-10000) builds the toggles that turn them on, and before the decimator (-14000)
    /// changes vertex counts. After the Automatic Outfit Toggle Creator (-20000), which only names them.
    /// </summary>
    internal class ClippingFixerHook : IVRCSDKPreprocessAvatarCallback {
        public int callbackOrder => -17000;

        public bool OnPreprocessAvatar(GameObject avatar) {
            if (ClippingFixerBuild.Running == null) ClippingFixerBuild.Apply(avatar);
            return true;
        }
    }

    /// <summary>
    /// The check's posing, in the check's own build: after VRCFury (-10000) and NDMF's main phases (-11000) have linked the outfit's
    /// bones to the avatar, before the mesh merger (-1500) and NDMF's optimizing phase (-1025) can merge meshes.
    /// </summary>
    internal class ClippingFixerSweepHook : IVRCSDKPreprocessAvatarCallback {
        public int callbackOrder => -1600;

        public bool OnPreprocessAvatar(GameObject avatar) {
            var job = ClippingFixerBuild.Running;
            if (job != null && job.clone == avatar) job.Run();
            return true;
        }
    }
}
