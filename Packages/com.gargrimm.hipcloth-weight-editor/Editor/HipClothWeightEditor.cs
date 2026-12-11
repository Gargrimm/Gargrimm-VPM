using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public sealed class HipClothWeightEditor : EditorWindow
{
    [SerializeField] private SkinnedMeshRenderer target;
    [SerializeField] private Animator animator;
    [SerializeField] private Transform hips;
    [SerializeField] private Transform left;
    [SerializeField] private Transform right;
    [SerializeField] private Transform mirrorSpace;
    [SerializeField] private bool symmetry;
    [SerializeField] private bool livePreview = true;
    [SerializeField] private float radius = 30f;
    [SerializeField] private float strength = 0.5f;

    private readonly HashSet<int> selection = new HashSet<int>();
    private const string OutputFolder = "Clothing Weight Editor";
    private const string InitialMeshLabel = "GargrimmInitialMesh_";

    private Mesh source;
    private Mesh initialMesh;
    private Mesh modifiedMesh;
    private bool initialMeshLinkMissing;
    private Vector3[] posed;
    private Transform[] poseBones;
    private Matrix4x4[] poseMatrices;
    private float[] poseBlendShapes;
    private Matrix4x4 poseRendererMatrix;
    private Vector3[] preview;
    private const double PreviewInterval = 0.1;
    private bool previewPending;
    private double nextPreviewTime;
    private int changed;
    private double moved;

    private bool painting;
    private readonly Vector3[] brushOutline = new Vector3[49];
    private int stroke;
    private string error;
    private Vector2 scroll;

    [MenuItem("Tools/Gargrimm/Clothing Weight Editor")]
    private static void Open()
    {
        GetWindow<HipClothWeightEditor>();
    }

    private void OnEnable()
    {
        language = Mathf.Clamp(EditorPrefs.GetInt(LanguagePreference, 0), 0, LanguageNames.Length - 1);
        UpdateWindowTitle();
        SceneView.duringSceneGui += SceneGUI;
        EditorApplication.update += UpdatePreview;
        Undo.undoRedoPerformed += ResetSelection;
    }

    private const string LanguagePreference = "Gargrimm.CrotchWeightEditor.Language";
    private static readonly string[] LanguageNames = { "English", "Español", "Deutsch", "日本語" };
    private int language;

    private string T(string english, string spanish, string german, string japanese)
    {
        switch (language)
        {
            case 1: return spanish;
            case 2: return german;
            case 3: return japanese;
            default: return english;
        }
    }

    private void UpdateWindowTitle()
    {
        titleContent = new GUIContent(T("Clothing Weights", "Pesos de ropa", "Kleidungsgewichte", "衣装のウェイト"));
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= SceneGUI;
        EditorApplication.update -= UpdatePreview;
        Undo.undoRedoPerformed -= ResetSelection;
        EndStroke();
    }

    private void ResetSelection()
    {
        EndStroke();
        painting = false;

        selection.Clear();
        source = target ? target.sharedMesh : null;
        ReadInitialMesh();
        modifiedMesh = source;
        posed = null;
        error = null;
        InvalidatePreview();
    }

    private void InvalidatePreview()
    {
        preview = null;
        previewPending = livePreview && selection.Count > 0;
        SceneView.RepaintAll();
        Repaint();
    }

    private void UpdatePreview()
    {
        if (!previewPending || EditorApplication.timeSinceStartup < nextPreviewTime)
            return;

        previewPending = false;
        if (!livePreview || selection.Count == 0 || strength <= 0 ||
            MeshIssue() != null || target.sharedMesh != source || GetBoneIndices(out _, out _, out _) != null)
            return;

        Run(Preview);
        nextPreviewTime = EditorApplication.timeSinceStartup + PreviewInterval;
    }

    private void OnGUI()
    {
        if (source != (target ? target.sharedMesh : null))
            ResetSelection();

        scroll = EditorGUILayout.BeginScrollView(scroll);
        int chosenLanguage = EditorGUILayout.Popup(T("Language", "Idioma", "Sprache", "言語"), language, LanguageNames);
        if (chosenLanguage != language)
        {
            language = chosenLanguage;
            EditorPrefs.SetInt(LanguagePreference, language);
            error = null;
            UpdateWindowTitle();
        }
        var renderer = (SkinnedMeshRenderer)EditorGUILayout.ObjectField(
            T("Clothing renderer", "Renderer de la prenda", "Kleidungs-Renderer", "衣装のレンダラー"), target, typeof(SkinnedMeshRenderer), true);
        if (renderer != target)
        {
            target = renderer;
            animator = target ? target.GetComponentInParent<Animator>() : null;
            mirrorSpace = animator ? animator.transform : null;
            AutoDetect();
            ResetSelection();
        }

        animator = (Animator)EditorGUILayout.ObjectField(T("Humanoid Animator", "Animator humanoide", "Humanoider Animator", "ヒューマノイド Animator"), animator, typeof(Animator), true);
        if (GUILayout.Button(T("Detect Bones", "Detectar huesos", "Knochen erkennen", "ボーンを検出")))
        {
            AutoDetect();
            InvalidatePreview();
        }

        EditorGUI.BeginChangeCheck();
        hips = BoneField(T("Hips", "Cadera (Hips)", "Hüfte (Hips)", "腰 (Hips)"), hips);
        left = BoneField(T("Left Upper Leg", "UpperLeg izquierdo", "Linker Oberschenkel", "左太もも"), left);
        right = BoneField(T("Right Upper Leg", "UpperLeg derecho", "Rechter Oberschenkel", "右太もも"), right);
        strength = EditorGUILayout.Slider(T("Transfer to Hips", "Transferencia a Hips", "Auf Hüfte übertragen", "腰への転送量"), strength, 0f, 1f);
        if (EditorGUI.EndChangeCheck())
            InvalidatePreview();

        radius = EditorGUILayout.Slider(T("Brush radius (pt)", "Radio del pincel (pt)", "Pinselradius (pt)", "ブラシの半径 (pt)"), radius, 4f, 120f);
        symmetry = EditorGUILayout.Toggle(T("Symmetric brush", "Pincel simétrico", "Symmetrischer Pinsel", "対称ブラシ"), symmetry);
        if (symmetry)
            mirrorSpace = BoneField(T("Plane X = 0 (local)", "Plano X = 0 (local)", "Ebene X = 0 (lokal)", "平面 X = 0 (ローカル)"), mirrorSpace);

        string issue = MeshIssue();
        if (issue != null)
            EditorGUILayout.HelpBox(issue, MessageType.Info);

        using (new EditorGUI.DisabledScope(issue != null))
        {
            string paintButton = painting
                ? T("Stop Painting", "Dejar de pintar", "Malen beenden", "ペイントを終了")
                : T("Start Painting", "Empezar a pintar", "Malen starten", "ペイントを開始");
            if (GUILayout.Button(paintButton))
            {
                painting = !painting;
                if (painting)
                    Run(CapturePose);
                else
                {
                    EndStroke();
                    SceneView.RepaintAll();
                }
            }

        }
        EditorGUILayout.HelpBox(T(
            "Click or drag to add vertices. Hold Shift to remove them and Alt to orbit. The brush starts at the clothing vertex nearest the cursor. For symmetry, use a neutral pose and use the avatar origin as the center.",
            "Clic o arrastre para añadir vértices. Mantén Mayús para quitarlos y Alt para orbitar. El pincel parte del vértice de la prenda más cercano al cursor. Para la simetría, usa una pose neutra y usa el origen del avatar como centro.",
            "Klicke oder ziehe, um Vertices hinzuzufügen. Halte die Umschalttaste zum Entfernen und Alt zum Drehen der Ansicht. Der Pinsel setzt am Kleidungsvertex an, der dem Cursor am nächsten liegt. Verwende für die Symmetrie eine neutrale Pose und den Avatar-Ursprung als Mitte.",
            "クリックまたはドラッグで頂点を追加します。Shift キーで選択を解除し、Alt キーで視点を回転します。ブラシはカーソルに最も近い衣装の頂点を起点とします。対称編集ではニュートラルポーズにして、アバターの原点を中心にしてください。"), MessageType.Info);
        EditorGUILayout.LabelField(T("Selected vertices", "Vértices seleccionados", "Ausgewählte Vertices", "選択中の頂点"), selection.Count.ToString());
        using (new EditorGUILayout.HorizontalScope())
        {
            using (new EditorGUI.DisabledScope(issue != null || selection.Count == source.vertexCount))
            {
                if (GUILayout.Button(T("Select All Vertices", "Seleccionar todos los vértices", "Alle Vertices auswählen", "すべての頂点を選択")))
                    Run(SelectAll);
            }

            using (new EditorGUI.DisabledScope(selection.Count == 0))
            {
                if (GUILayout.Button(T("Clear Selection", "Limpiar selección", "Auswahl aufheben", "選択を解除")))
                {
                    selection.Clear();
                    InvalidatePreview();
                }
            }
        }

        EditorGUI.BeginChangeCheck();
        livePreview = EditorGUILayout.Toggle(T("Live preview", "Previsualización automática", "Live-Vorschau", "ライブプレビュー"), livePreview);
        if (EditorGUI.EndChangeCheck())
            InvalidatePreview();

        string boneIssue = GetBoneIndices(out _, out _, out _);
        if (issue == null && boneIssue != null)
            EditorGUILayout.HelpBox(boneIssue, MessageType.Warning);

        using (new EditorGUI.DisabledScope(issue != null || boneIssue != null || selection.Count == 0 || strength <= 0))
        {
            if (!livePreview && GUILayout.Button(T("Preview Current Pose", "Previsualizar en la pose actual", "Vorschau der aktuellen Pose", "現在のポーズでプレビュー")))
                Run(Preview);
            if (GUILayout.Button(T("Save and Assign Copy", "Guardar copia y asignar", "Kopie speichern und zuweisen", "コピーを保存して割り当て")))
                Run(Apply);
        }

        if (issue == null)
        {
            var displayedOriginal = initialMesh ? initialMesh : initialMeshLinkMissing ? null : source;
            EditorGUI.BeginChangeCheck();
            var chosenOriginal = (Mesh)EditorGUILayout.ObjectField(
                T("Original Mesh", "Malla original", "Ursprüngliches Mesh", "元のメッシュ"),
                displayedOriginal, typeof(Mesh), false);
            if (EditorGUI.EndChangeCheck())
                initialMesh = chosenOriginal;

            using (new EditorGUILayout.HorizontalScope())
            {
                modifiedMesh = (Mesh)EditorGUILayout.ObjectField(
                    T("Modified Mesh", "Malla modificada", "Bearbeitetes Mesh", "変更後のメッシュ"),
                    modifiedMesh, typeof(Mesh), false);
                using (new EditorGUI.DisabledScope(!modifiedMesh || modifiedMesh == source))
                {
                    if (GUILayout.Button(T("Assign", "Asignar", "Zuweisen", "割り当て"), GUILayout.ExpandWidth(false)))
                        Run(AssignModifiedMesh);
                }
            }

            if (initialMeshLinkMissing && !initialMesh)
                EditorGUILayout.HelpBox(T("Unity cannot find the original mesh for this copy. You can assign it manually.", "La copia referencia una malla inicial que Unity no encuentra. Puedes asignarla manualmente.", "Unity findet das ursprüngliche Mesh dieser Kopie nicht. Du kannst es manuell zuweisen.", "このコピーの元のメッシュが見つかりません。手動で割り当てられます。"), MessageType.Warning);

            using (new EditorGUI.DisabledScope(!initialMesh || initialMesh == source))
            {
                if (GUILayout.Button(T("Restore Original Mesh", "Restaurar malla inicial", "Ursprüngliches Mesh wiederherstellen", "元のメッシュに戻す")))
                    Run(RestoreInitialMesh);
            }
        }

        if (preview != null)
            EditorGUILayout.HelpBox(
                string.Format(T(
                    "Changed vertices: {0}. Average transfer: {1:P1}. Cyan shows the original position, and orange shows the corrected position. Try posing with the legs apart.",
                    "Vértices con cambios: {0}. Transferencia media: {1:P1}. Cian indica la posición original y naranja la corregida. Prueba con las piernas separadas.",
                    "Geänderte Vertices: {0}. Durchschnittliche Übertragung: {1:P1}. Cyan zeigt die ursprüngliche Position, Orange die korrigierte Position. Teste eine Pose mit gespreizten Beinen.",
                    "変更された頂点: {0}。平均転送量: {1:P1}。水色は元の位置、オレンジは補正後の位置です。脚を開いたポーズで確認してください。"),
                    changed, changed > 0 ? moved / changed : 0),
                MessageType.Info);
        if (!string.IsNullOrEmpty(error))
            EditorGUILayout.HelpBox(error, MessageType.Warning);
        EditorGUILayout.EndScrollView();
    }

    private static Transform BoneField(string label, Transform value)
    {
        return (Transform)EditorGUILayout.ObjectField(label, value, typeof(Transform), true);
    }

    private void SelectAll()
    {
        if (PoseChanged())
            CapturePose();
        for (int i = 0; i < source.vertexCount; i++)
            selection.Add(i);
        InvalidatePreview();
    }

    private static readonly string[] HipNames = { "hips", "pelvis", "hip" };
    private static readonly string[] LeftLegNames = { "leftupperleg", "upperlegleft", "upperlegl", "lupperleg",
        "leftthigh", "thighleft", "thighl", "lthigh", "uplegl", "leftupleg", "lupleg" };
    private static readonly string[] RightLegNames = { "rightupperleg", "upperlegright", "upperlegr", "rupperleg",
        "rightthigh", "thighright", "thighr", "rthigh", "uplegr", "rightupleg", "rupleg" };

    private void AutoDetect()
    {
        var humanoidHip = HumanoidBone(HumanBodyBones.Hips);
        var humanoidLeft = HumanoidBone(HumanBodyBones.LeftUpperLeg);
        var humanoidRight = HumanoidBone(HumanBodyBones.RightUpperLeg);
        var bones = target ? target.bones : Array.Empty<Transform>();
        hips = left = right = null;
        if (!target || !target.gameObject.scene.IsValid())
            return;

        for (Transform level = target.transform; level && (!hips || !left || !right); level = level.parent)
            FindBonesAtLevel(level, bones, humanoidHip, humanoidLeft, humanoidRight);

        if (!hips && humanoidHip && Array.IndexOf(bones, humanoidHip) >= 0)
            hips = humanoidHip;
        if (!left && humanoidLeft && Array.IndexOf(bones, humanoidLeft) >= 0)
            left = humanoidLeft;
        if (!right && humanoidRight && Array.IndexOf(bones, humanoidRight) >= 0)
            right = humanoidRight;
    }

    private void FindBonesAtLevel(Transform level, Transform[] bones,
        Transform humanoidHip, Transform humanoidLeft, Transform humanoidRight)
    {
        Transform parent = level.parent;
        var roots = parent ? null : level.gameObject.scene.GetRootGameObjects();
        int siblingCount = parent ? parent.childCount : roots.Length;

        int bestCount = 0;
        int bestScore = 0;
        Transform bestHip = null;
        Transform bestLeft = null;
        Transform bestRight = null;
        for (int i = 0; i < siblingCount; i++)
        {
            Transform sibling = parent ? parent.GetChild(i) : roots[i].transform;
            if (sibling == target.transform || !sibling.name.StartsWith("Armature", StringComparison.OrdinalIgnoreCase))
                continue;

            int hipScore = 0, leftScore = 0, rightScore = 0;
            var localHip = hips ? null : FindArmatureBone(bones, sibling, humanoidHip, HipNames, out hipScore);
            var localLeft = left ? null : FindArmatureBone(bones, sibling, humanoidLeft, LeftLegNames, out leftScore);
            var localRight = right ? null : FindArmatureBone(bones, sibling, humanoidRight, RightLegNames, out rightScore);
            int count = (localHip ? 1 : 0) + (localLeft ? 1 : 0) + (localRight ? 1 : 0);
            int score = hipScore + leftScore + rightScore;
            if (count < bestCount || (count == bestCount && score <= bestScore))
                continue;

            bestCount = count;
            bestScore = score;
            bestHip = localHip;
            bestLeft = localLeft;
            bestRight = localRight;
        }

        if (bestHip) hips = bestHip;
        if (bestLeft) left = bestLeft;
        if (bestRight) right = bestRight;
    }

    private static Transform FindArmatureBone(Transform[] bones, Transform armature,
        Transform humanoidBone, string[] aliases, out int bestScore)
    {
        bestScore = 0;
        Transform best = null;
        string humanoidName = humanoidBone ? NormalizeBoneName(humanoidBone.name) : null;
        foreach (var bone in bones)
        {
            if (!bone || !bone.IsChildOf(armature))
                continue;

            string name = NormalizeBoneName(bone.name);
            int score = bone == humanoidBone ? 4 : name == humanoidName ? 3 : 0;
            foreach (string alias in aliases)
            {
                if (name == alias)
                    score = Math.Max(score, 2);
                else if (name.EndsWith(alias, StringComparison.Ordinal))
                    score = Math.Max(score, 1);
            }

            if (score <= bestScore)
                continue;
            best = bone;
            bestScore = score;
        }
        return best;
    }

    private static string NormalizeBoneName(string name)
    {
        int namespaceEnd = name.LastIndexOf(':');
        var result = new System.Text.StringBuilder(name.Length);
        for (int i = namespaceEnd + 1; i < name.Length; i++)
        {
            if (char.IsLetter(name[i]))
                result.Append(char.ToLowerInvariant(name[i]));
        }
        return result.ToString();
    }

    private Transform HumanoidBone(HumanBodyBones bone)
    {
        if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.isHuman)
            return null;
        return animator.GetBoneTransform(bone);
    }

    private string MeshIssue()
    {
        if (!target || !source)
            return T("Drag the clothing SkinnedMeshRenderer from the Hierarchy.", "Arrastra el SkinnedMeshRenderer de la prenda desde la jerarquía.", "Ziehe den SkinnedMeshRenderer der Kleidung aus der Hierarchie hierher.", "衣装の SkinnedMeshRenderer をヒエラルキーからドラッグしてください。");
        if (EditorUtility.IsPersistent(target))
            return T("Use an instance from the Hierarchy or open the prefab for editing.", "Usa una instancia en la jerarquía o abre el prefab editable.", "Verwende eine Instanz aus der Hierarchie oder öffne das Prefab zur Bearbeitung.", "ヒエラルキー内のインスタンスを使うか、プレハブを編集モードで開いてください。");
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            return T("Exit Play Mode to edit the clothing.", "Sal del modo Play para editar la prenda.", "Beende den Play-Modus, um die Kleidung zu bearbeiten.", "衣装を編集するには再生モードを終了してください。");
        return null;
    }

    private string GetBoneIndices(out int hipIndex, out int leftIndex, out int rightIndex)
    {
        hipIndex = leftIndex = rightIndex = -1;
        if (!target || !source)
            return T("Select a renderer.", "Selecciona un renderer.", "Wähle einen Renderer aus.", "レンダラーを選択してください。");
        if (!hips || !left || !right || hips == left || hips == right || left == right)
            return T("Assign three different bones.", "Asigna tres huesos distintos.", "Weise drei unterschiedliche Knochen zu.", "異なるボーンを3本割り当ててください。");
        var bones = target.bones;
        hipIndex = Array.IndexOf(bones, hips);
        leftIndex = Array.IndexOf(bones, left);
        rightIndex = Array.IndexOf(bones, right);
        if (hipIndex < 0 || leftIndex < 0 || rightIndex < 0)
            return T("The renderer must use all three bones. If the clothing has its own armature, assign its bones.", "Los tres huesos deben estar en el renderer. Si la ropa tiene armature propio, asigna sus huesos.", "Der Renderer muss alle drei Knochen verwenden. Hat die Kleidung ein eigenes Skelett, weise dessen Knochen zu.", "レンダラーが使用するボーンを3本指定してください。衣装に専用のアーマチュアがある場合は、そのボーンを割り当ててください。");
        if (Array.LastIndexOf(bones, hips) != hipIndex ||
            Array.LastIndexOf(bones, left) != leftIndex ||
            Array.LastIndexOf(bones, right) != rightIndex)
            return T("The renderer has duplicate entries for one or more selected bones.", "El renderer tiene entradas duplicadas para alguno de los huesos seleccionados.", "Der Renderer enthält doppelte Einträge für mindestens einen ausgewählten Knochen.", "選択したボーンの一部がレンダラーに重複して登録されています。");
        if (source.bindposeCount != bones.Length)
            return T("The bind pose count does not match the bone count of the renderer.", "El número de bind poses no coincide con los huesos del renderer.", "Die Anzahl der Bind-Posen stimmt nicht mit der Anzahl der Renderer-Knochen überein.", "バインドポーズ数がレンダラーのボーン数と一致しません。");
        return null;
    }

    private void Run(Action operation, bool repaintScene = true)
    {
        error = null;
        try { operation(); }
        catch (Exception ex) { error = ex.Message; }
        if (repaintScene)
            SceneView.RepaintAll();
        Repaint();
    }

    private void CapturePose()
    {
        posed = null;
        preview = null;
        posed = BakeInWorldSpace(source);
        previewPending = livePreview && selection.Count > 0;
        poseRendererMatrix = target.transform.localToWorldMatrix;
        poseBones = target.bones;
        poseMatrices = new Matrix4x4[poseBones.Length];
        for (int i = 0; i < poseBones.Length; i++)
            poseMatrices[i] = poseBones[i] ? poseBones[i].localToWorldMatrix : default;

        poseBlendShapes = new float[source.blendShapeCount];
        for (int i = 0; i < poseBlendShapes.Length; i++)
            poseBlendShapes[i] = target.GetBlendShapeWeight(i);
    }

    private bool PoseChanged()
    {
        if (posed == null || poseRendererMatrix != target.transform.localToWorldMatrix)
            return true;

        var bones = target.bones;
        if (bones.Length != poseBones.Length)
            return true;
        for (int i = 0; i < bones.Length; i++)
        {
            if (bones[i] != poseBones[i] || (bones[i] && bones[i].localToWorldMatrix != poseMatrices[i]))
                return true;
        }
        for (int i = 0; i < poseBlendShapes.Length; i++)
        {
            if (target.GetBlendShapeWeight(i) != poseBlendShapes[i])
                return true;
        }
        return false;
    }

    private Vector3[] BakeInWorldSpace(Mesh mesh)
    {
        var temporary = new GameObject(T("Temporary Weight Capture", "Captura temporal de pesos", "Temporäre Gewichtserfassung", "一時ウェイト取得")) { hideFlags = HideFlags.HideAndDontSave };
        var baked = new Mesh { hideFlags = HideFlags.HideAndDontSave };
        try
        {
            // An unparented renderer at the world origin has the same local and world space.
            // Its bones still use the avatar's world transforms and the mesh's original bind poses.
            var renderer = temporary.AddComponent<SkinnedMeshRenderer>();
            renderer.enabled = false;
            renderer.sharedMesh = mesh;
            renderer.bones = target.bones;
            renderer.rootBone = target.rootBone;
            renderer.quality = target.quality;
            for (int i = 0; i < mesh.blendShapeCount; i++)
                renderer.SetBlendShapeWeight(i, target.GetBlendShapeWeight(i));

            renderer.BakeMesh(baked, false);
            var vertices = baked.vertices;
            if (vertices.Length == 0 || vertices.Length != mesh.vertexCount)
                throw new InvalidOperationException(T("Unity could not capture the vertices of this clothing mesh.", "Unity no pudo capturar los vértices de esta prenda.", "Unity konnte die Vertices dieses Kleidungs-Meshes nicht erfassen.", "この衣装メッシュの頂点を取得できませんでした。"));
            return vertices;
        }
        finally
        {
            DestroyImmediate(temporary);
            DestroyImmediate(baked);
        }
    }

    private void SceneGUI(SceneView view)
    {
        if (MeshIssue() != null || source != target.sharedMesh)
        {
            EndStroke();
            return;
        }

        var evt = Event.current;
        int id = GUIUtility.GetControlID(FocusType.Passive);
        if (evt.type == EventType.MouseUp || evt.type == EventType.Ignore || !painting)
            EndStroke();

        if (painting && !evt.alt)
        {
            if (evt.type == EventType.Layout)
                HandleUtility.AddControl(id, 0f);
            if (evt.type == EventType.MouseMove || evt.type == EventType.MouseDrag)
                view.Repaint();
        }

        bool start = evt.type == EventType.MouseDown && GUIUtility.hotControl == 0 && HandleUtility.nearestControl == id;
        bool drag = evt.type == EventType.MouseDrag && stroke == id && GUIUtility.hotControl == id;
        if (painting && !evt.alt && evt.button == 0 && (start || drag))
        {
            if (PoseChanged())
                Run(CapturePose, false);

            if (start)
            {
                stroke = id;
                GUIUtility.hotControl = id;
            }
            if (posed != null)
                Paint(view, evt.mousePosition, evt.shift, start);
            evt.Use();
        }

        if (evt.type != EventType.Repaint)
            return;
        if (painting && !evt.alt && EditorWindow.mouseOverWindow == view)
            DrawBrushCursor(evt.mousePosition, evt.shift);

        if (selection.Count > 0 && PoseChanged())
            Run(CapturePose, false);
        if (posed == null)
            return;

        var oldColor = Handles.color;
        var oldDepth = Handles.zTest;
        Handles.zTest = CompareFunction.Always;
        foreach (int index in selection)
        {
            Vector3 before = posed[index];
            Handles.color = Color.cyan;
            Handles.DotHandleCap(0, before, Quaternion.identity, HandleUtility.GetHandleSize(before) * 0.025f, EventType.Repaint);
            if (preview == null)
                continue;
            Vector3 after = preview[index];
            if ((after - before).sqrMagnitude < 0.0000000001f)
                continue;
            Handles.color = new Color(1f, 0.55f, 0.15f);
            Handles.DrawLine(before, after);
            Handles.DotHandleCap(0, after, Quaternion.identity, HandleUtility.GetHandleSize(after) * 0.03f, EventType.Repaint);
        }
        Handles.color = oldColor;
        Handles.zTest = oldDepth;
    }

    private void DrawBrushCursor(Vector2 mouse, bool erase)
    {
        for (int i = 0; i < brushOutline.Length; i++)
        {
            float angle = 2f * Mathf.PI * i / (brushOutline.Length - 1);
            brushOutline[i] = mouse + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
        }

        Color oldColor = Handles.color;
        Handles.BeginGUI();
        Handles.color = Color.black;
        Handles.DrawAAPolyLine(4f, brushOutline);
        Handles.color = erase ? new Color(1f, 0.6f, 0.2f) : Color.cyan;
        Handles.DrawAAPolyLine(2f, brushOutline);
        Handles.color = oldColor;
        Handles.EndGUI();
    }

    private void EndStroke()
    {
        if (stroke != 0 && GUIUtility.hotControl == stroke)
            GUIUtility.hotControl = 0;
        stroke = 0;
    }

    private void Paint(SceneView view, Vector2 mouse, bool erase, bool showFeedback)
    {
        var camera = view.camera;
        float nearestSquared = radius * radius;
        float nearestDepth = float.PositiveInfinity;
        Vector3 center = default;
        foreach (Vector3 vertex in posed)
        {
            float depth = camera.WorldToViewportPoint(vertex).z;
            if (depth < camera.nearClipPlane)
                continue;

            float distanceSquared = (HandleUtility.WorldToGUIPoint(vertex) - mouse).sqrMagnitude;
            if (distanceSquared > nearestSquared || (distanceSquared == nearestSquared && depth >= nearestDepth))
                continue;

            nearestSquared = distanceSquared;
            nearestDepth = depth;
            center = vertex;
        }

        if (float.IsPositiveInfinity(nearestDepth))
        {
            if (showFeedback)
                view.ShowNotification(new GUIContent(T("No vertices within the brush. Increase the brush radius.",
                    "No hay vértices dentro del pincel. Aumenta el radio.",
                    "Keine Vertices im Pinselbereich. Vergrößere den Pinselradius.",
                    "ブラシの範囲に頂点がありません。半径を大きくしてください。")));
            return;
        }

        var plane = new Plane(camera.transform.forward, center);
        Vector2 centerPoint = HandleUtility.WorldToGUIPoint(center);
        var edgeRay = HandleUtility.GUIPointToWorldRay(centerPoint + Vector2.right * radius);
        if (!plane.Raycast(edgeRay, out float edgeDistance))
            return;

        float worldRadiusSquared = (edgeRay.GetPoint(edgeDistance) - center).sqrMagnitude;
        var frame = mirrorSpace ? mirrorSpace : target.transform;
        var mirror = frame.InverseTransformPoint(center);
        mirror.x = -mirror.x;
        mirror = frame.TransformPoint(mirror);

        bool edited = false;
        for (int i = 0; i < posed.Length; i++)
        {
            Vector3 world = posed[i];
            if ((world - center).sqrMagnitude > worldRadiusSquared &&
                (!symmetry || (world - mirror).sqrMagnitude > worldRadiusSquared))
                continue;
            edited |= erase ? selection.Remove(i) : selection.Add(i);
        }
        if (edited)
            InvalidatePreview();
    }

    private Mesh BuildCopy()
    {
        string issue = GetBoneIndices(out int hip, out int legA, out int legB);
        if (issue != null)
            throw new InvalidOperationException(issue);

        var counts = source.GetBonesPerVertex();
        var original = source.GetAllBoneWeights();
        if (counts.Length != source.vertexCount)
            throw new InvalidOperationException(T("This mesh does not expose skin weights in the Editor.", "La malla no expone pesos de skinning en el editor.", "Für dieses Mesh sind im Editor keine Skinning-Gewichte verfügbar.", "このメッシュのスキンウェイトをエディターで取得できません。"));

        var output = new List<BoneWeight1>(original.Length);
        var newCounts = new byte[counts.Length];
        var vertex = new List<BoneWeight1>();
        int offset = 0;
        int edited = 0;
        double totalMoved = 0;
        for (int index = 0; index < counts.Length; index++)
        {
            vertex.Clear();
            for (int i = 0; i < counts[index]; i++)
                vertex.Add(original[offset++]);

            if (selection.Contains(index) && Redistribute(vertex, hip, legA, legB, strength, out double transfer))
            {
                if (vertex.Count > byte.MaxValue)
                    throw new InvalidOperationException(T("A vertex exceeds the Unity bone influence limit.", "Un vértice supera el límite de influencias de Unity.", "Ein Vertex überschreitet Unitys Grenzwert für Knocheneinflüsse.", "頂点に設定されたボーンの影響数が Unity の上限を超えています。"));
                edited++;
                totalMoved += transfer;
            }

            newCounts[index] = (byte)vertex.Count;
            output.AddRange(vertex);
        }

        var copy = Instantiate(source);
        try
        {
            using (var nativeCounts = new NativeArray<byte>(newCounts, Allocator.Temp))
            using (var weights = new NativeArray<BoneWeight1>(output.ToArray(), Allocator.Temp))
                copy.SetBoneWeights(nativeCounts, weights);
            changed = edited;
            moved = totalMoved;
            return copy;
        }
        catch
        {
            DestroyImmediate(copy);
            throw;
        }
    }

    private static bool Redistribute(List<BoneWeight1> weights, int hip, int legA, int legB,
        float fraction, out double transfer)
    {
        transfer = 0;
        double sum = 0;
        for (int i = weights.Count - 1; i >= 0; i--)
        {
            var weight = weights[i];
            sum += weight.weight;
            if (weight.boneIndex != legA && weight.boneIndex != legB)
                continue;
            float remaining = weight.weight * (1f - fraction);
            transfer += weight.weight - remaining;
            if (remaining <= 0f)
                weights.RemoveAt(i);
            else
                weights[i] = new BoneWeight1 { boneIndex = weight.boneIndex, weight = remaining };
        }
        if (transfer <= 0 || sum <= 0)
            return false;

        int hipSlot = weights.FindIndex(weight => weight.boneIndex == hip);
        if (hipSlot < 0)
        {
            hipSlot = weights.Count;
            weights.Add(new BoneWeight1 { boneIndex = hip });
        }
        var pelvis = weights[hipSlot];
        pelvis.weight += (float)transfer;
        weights[hipSlot] = pelvis;

        for (int i = 0; i < weights.Count; i++)
        {
            var weight = weights[i];
            weight.weight = (float)(weight.weight / sum);
            weights[i] = weight;
        }
        weights.Sort((a, b) => b.weight.CompareTo(a.weight));
        transfer /= sum;
        return true;
    }

    private void Preview()
    {
        if (PoseChanged())
            CapturePose();
        previewPending = false;
        var copy = BuildCopy();
        try { preview = BakeInWorldSpace(copy); }
        finally { DestroyImmediate(copy); }
    }

    private void ReadInitialMesh()
    {
        initialMesh = null;
        initialMeshLinkMissing = false;
        if (!source || !EditorUtility.IsPersistent(source))
            return;

        foreach (string label in AssetDatabase.GetLabels(source))
        {
            if (!label.StartsWith(InitialMeshLabel, StringComparison.Ordinal))
                continue;
            if (GlobalObjectId.TryParse(label.Substring(InitialMeshLabel.Length), out var id))
                initialMesh = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as Mesh;
            initialMeshLinkMissing = !initialMesh;
            break;
        }
    }

    private void RestoreInitialMesh()
    {
        if (initialMesh.vertexCount != source.vertexCount ||
            initialMesh.bindposeCount != target.bones.Length)
            throw new InvalidOperationException(T("The original mesh must match the vertex and bone counts of the clothing mesh.", "La malla inicial debe coincidir con los vértices y el armature de la prenda.", "Das ursprüngliche Mesh muss dieselbe Anzahl an Vertices und Knochen wie die Kleidung haben.", "元のメッシュの頂点数とボーン数は衣装と一致する必要があります。"));

        AssignMesh(initialMesh, T("Restore Original Mesh", "Restaurar malla inicial", "Ursprüngliches Mesh wiederherstellen", "元のメッシュに戻す"));
    }

    private void AssignModifiedMesh()
    {
        if (modifiedMesh.vertexCount != source.vertexCount || modifiedMesh.bindposeCount != target.bones.Length)
            throw new InvalidOperationException(T(
                "The modified mesh must match the vertex and bone counts of the clothing mesh.",
                "La malla modificada debe tener el mismo número de vértices y huesos que la prenda.",
                "Das bearbeitete Mesh muss dieselbe Anzahl an Vertices und Knochen wie die Kleidung haben.",
                "変更後のメッシュの頂点数とボーン数は衣装と一致する必要があります。"));

        Mesh previousOriginal = initialMesh ? initialMesh : initialMeshLinkMissing ? null : source;
        AssignMesh(modifiedMesh, T("Assign Modified Mesh", "Asignar malla modificada",
            "Bearbeitetes Mesh zuweisen", "変更後のメッシュを割り当て"));
        if (!initialMesh && previousOriginal && previousOriginal != source)
            initialMesh = previousOriginal;
    }

    private void AssignMesh(Mesh mesh, string undoName)
    {
        var blendShapes = new float[mesh.blendShapeCount];
        for (int i = 0; i < blendShapes.Length; i++)
        {
            int oldIndex = source.GetBlendShapeIndex(mesh.GetBlendShapeName(i));
            if (oldIndex >= 0)
                blendShapes[i] = target.GetBlendShapeWeight(oldIndex);
        }

        Undo.RegisterCompleteObjectUndo(target, undoName);
        target.sharedMesh = mesh;
        for (int i = 0; i < blendShapes.Length; i++)
            target.SetBlendShapeWeight(i, blendShapes[i]);
        PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        ResetSelection();
    }

    private string GetOutputPath(Mesh baseline)
    {
        string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(target.gameObject);
        if (string.IsNullOrEmpty(prefabPath))
            prefabPath = PrefabStageUtility.GetPrefabStage(target.gameObject)?.assetPath;

        string prefabName = string.IsNullOrEmpty(prefabPath)
            ? target.transform.root.name
            : Path.GetFileNameWithoutExtension(prefabPath);
        string folder = EnsureAssetFolder("Assets", OutputFolder);
        folder = EnsureAssetFolder(folder, SafeAssetName(prefabName, "Clothing"));
        const string correctionSuffix = @"(?:_Hips(?:[ _]\d+)?)+$";
        string baseName = Regex.Replace(baseline.name, correctionSuffix, "", RegexOptions.IgnoreCase);
        string fileName = SafeAssetName(baseName, "Corrected Mesh") + "_Hips";
        return AssetDatabase.GenerateUniqueAssetPath($"{folder}/{fileName}.asset");
    }

    private string EnsureAssetFolder(string parent, string name)
    {
        string path = $"{parent}/{name}";
        if (AssetDatabase.IsValidFolder(path))
            return path;

        string guid = AssetDatabase.CreateFolder(parent, name);
        string createdPath = AssetDatabase.GUIDToAssetPath(guid);
        if (string.IsNullOrEmpty(createdPath) || !AssetDatabase.IsValidFolder(createdPath))
            throw new InvalidOperationException(string.Format(
                T("Unity could not create the output folder {0}.", "Unity no pudo crear la carpeta de guardado {0}.",
                    "Unity konnte den Ausgabeordner {0} nicht erstellen.", "保存先フォルダー {0} を作成できませんでした。"), path));
        return createdPath;
    }

    private static string SafeAssetName(string name, string fallback)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        name = name.Trim().TrimEnd('.', ' ');
        return string.IsNullOrEmpty(name) ? fallback : name;
    }

    private void Apply()
    {
        if (initialMeshLinkMissing && !initialMesh)
            throw new InvalidOperationException(T("Assign the original mesh before saving another correction of this copy.", "Asigna la malla inicial para guardar otra corrección de esta copia.", "Weise das ursprüngliche Mesh zu, bevor du eine weitere Korrektur dieser Kopie speicherst.", "このコピーを再調整して保存する前に、元のメッシュを割り当ててください。"));
        var baseline = initialMesh ? initialMesh : source;
        if (!EditorUtility.IsPersistent(baseline))
            throw new InvalidOperationException(T("Assign an original mesh saved in the project.", "Asigna una malla inicial guardada en el proyecto.", "Weise ein im Projekt gespeichertes ursprüngliches Mesh zu.", "プロジェクトに保存されている元のメッシュを割り当ててください。"));
        if (baseline.vertexCount != source.vertexCount || baseline.bindposeCount != source.bindposeCount)
            throw new InvalidOperationException(T("The original mesh must match the vertex and bone counts of the clothing mesh.", "La malla inicial debe coincidir con los vértices y el armature de la prenda.", "Das ursprüngliche Mesh muss dieselbe Anzahl an Vertices und Knochen wie die Kleidung haben.", "元のメッシュの頂点数とボーン数は衣装と一致する必要があります。"));
        var baselineId = GlobalObjectId.GetGlobalObjectIdSlow(baseline);

        var copy = BuildCopy();
        try
        {
            if (changed == 0)
                throw new InvalidOperationException(T("The selection has no upper-leg weight to transfer.", "La selección no tiene peso de muslo para transferir.", "Die Auswahl enthält keine übertragbaren Oberschenkelgewichte.", "選択した頂点に転送できる太もものウェイトがありません。"));

            string path = GetOutputPath(baseline);
            copy.name = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(copy, path);

            AssetDatabase.SetLabels(copy, new[] { InitialMeshLabel + baselineId });
            AssignMesh(copy, T("Assign Corrected Mesh", "Asignar mesh con pesos corregidos", "Korrigiertes Mesh zuweisen", "補正済みメッシュを割り当て"));
            EditorGUIUtility.PingObject(copy);
        }
        finally
        {
            if (!EditorUtility.IsPersistent(copy))
                DestroyImmediate(copy);
        }
    }
}
