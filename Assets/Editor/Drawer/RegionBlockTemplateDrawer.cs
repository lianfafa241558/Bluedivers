using UnityEditor;
using UnityEngine;
using FPSGame.Data;

namespace FPSGame.EditorExt
{
    /// <summary>可编辑建筑区块模板绘制器：名称/权重/旋转/宽深 + 二维布尔格子面板（true=蓝=建筑，false=灰=道路，点击切换）。</summary>
    [CustomPropertyDrawer(typeof(RegionBlockTemplate))]
    public class RegionBlockTemplateDrawer : PropertyDrawer
    {
        private const float CellPitch = 20f;
        private const float CellSize = 18f;
        private const float GridPad = 4f;

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            float line = EditorGUIUtility.singleLineHeight;
            float spacing = EditorGUIUtility.standardVerticalSpacing;
            SerializedProperty heightProp = property.FindPropertyRelative("Height");
            int h = heightProp != null ? Mathf.Clamp(heightProp.intValue, 1, 40) : 2;
            float gridH = h * CellPitch + GridPad * 2f;
            // 标题行 + 参数行 + 格子标题行 + 格子 + 说明行
            return line * 3f + gridH + line + spacing * 4f + 8f;
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            EditorGUI.BeginProperty(position, label, property);

            SerializedProperty nameProp = property.FindPropertyRelative("Name");
            SerializedProperty weightProp = property.FindPropertyRelative("Weight");
            SerializedProperty rotateProp = property.FindPropertyRelative("AllowRotation");
            SerializedProperty widthProp = property.FindPropertyRelative("Width");
            SerializedProperty heightProp = property.FindPropertyRelative("Height");
            SerializedProperty cellsProp = property.FindPropertyRelative("Cells");
            if (nameProp == null || weightProp == null || rotateProp == null
                || widthProp == null || heightProp == null || cellsProp == null)
            {
                EditorGUI.PropertyField(position, property, label, true);
                EditorGUI.EndProperty();
                return;
            }

            float line = EditorGUIUtility.singleLineHeight;
            float spacing = EditorGUIUtility.standardVerticalSpacing;
            float x = position.x;
            float y = position.y;
            float w = position.width;

            // 参数行 1：名称 / 权重 / 允许旋转
            float nameLabelW = 34f;
            float weightLabelW = 34f;
            float rotateW = 86f;
            float nameW = Mathf.Max(70f, w - nameLabelW - weightLabelW - rotateW - 80f);
            float curX = x;
            EditorGUI.LabelField(new Rect(curX, y, nameLabelW, line), "名称");
            curX += nameLabelW;
            EditorGUI.PropertyField(new Rect(curX, y, nameW, line), nameProp, GUIContent.none);
            curX += nameW + 6f;
            EditorGUI.LabelField(new Rect(curX, y, weightLabelW, line), "权重");
            curX += weightLabelW;
            float weightW = 44f;
            EditorGUI.PropertyField(new Rect(curX, y, weightW, line), weightProp, GUIContent.none);
            curX += weightW + 6f;
            EditorGUI.PropertyField(new Rect(curX, y, rotateW, line), rotateProp, new GUIContent("允许旋转"));
            y += line + spacing;

            // 参数行 2：宽/深 + 物理尺寸提示
            int oldW = Mathf.Clamp(widthProp.intValue, 1, 40);
            int oldH = Mathf.Clamp(heightProp.intValue, 1, 40);
            float wLabelW = 34f;
            float hLabelW = 34f;
            curX = x;
            EditorGUI.LabelField(new Rect(curX, y, wLabelW, line), "宽(格)");
            curX += wLabelW;
            float fieldW = 42f;
            EditorGUI.PropertyField(new Rect(curX, y, fieldW, line), widthProp, GUIContent.none);
            curX += fieldW + 8f;
            EditorGUI.LabelField(new Rect(curX, y, hLabelW, line), "深(格)");
            curX += hLabelW;
            EditorGUI.PropertyField(new Rect(curX, y, fieldW, line), heightProp, GUIContent.none);
            curX += fieldW + 8f;

            int newW = Mathf.Clamp(widthProp.intValue, 1, 40);
            int newH = Mathf.Clamp(heightProp.intValue, 1, 40);
            if (newW != oldW || newH != oldH)
            {
                ResizeCells(cellsProp, oldW, oldH, newW, newH);
                widthProp.intValue = newW;
                heightProp.intValue = newH;
                property.serializedObject.ApplyModifiedProperties();
                cellsProp = property.FindPropertyRelative("Cells");
            }

            int cellsPerCell = property.serializedObject.targetObject is AdditionalFactorData_SO config
                && config.GridCellSize > 0
                ? config.GridCellSize
                : AdditionalFactorData_SO.DefaultGridCellSize;
            string sizeHint = $"{newW * cellsPerCell}×{newH * cellsPerCell}m（1 格 = {cellsPerCell}m）";
            float hintX = curX + 6f;
            float hintW = Mathf.Max(0f, x + w - hintX);
            if (hintW > 10f)
            {
                EditorGUI.LabelField(new Rect(hintX, y, hintW, line), sizeHint, EditorStyles.miniLabel);
            }
            y += line + spacing;

            // 格子标题
            EditorGUI.LabelField(new Rect(x, y, w, line), "建筑（蓝） / 道路（灰）点击切换", EditorStyles.miniBoldLabel);
            y += line + spacing;

            // 格子面板
            float gridW = newW * CellPitch;
            float gridH = newH * CellPitch;
            Rect gridRect = new Rect(x, y, Mathf.Min(w, Mathf.Max(gridW + GridPad * 2f, 40f)), gridH + GridPad * 2f);
            EditorGUI.DrawRect(gridRect, new Color(0.12f, 0.12f, 0.12f, 0.75f));

            Color oldBg = GUI.backgroundColor;
            for (int z = 0; z < newH; z++)
            {
                for (int cx = 0; cx < newW; cx++)
                {
                    int index = z * newW + cx;
                    if (index >= cellsProp.arraySize) continue;
                    SerializedProperty cell = cellsProp.GetArrayElementAtIndex(index);
                    Rect cellRect = new Rect(x + GridPad + cx * CellPitch, y + GridPad + z * CellPitch, CellSize, CellSize);
                    bool building = cell.boolValue;
                    GUI.backgroundColor = building ? new Color(0.25f, 0.55f, 1f, 1f) : new Color(0.38f, 0.38f, 0.38f, 1f);
                    if (GUI.Button(cellRect, building ? "1" : "0", EditorStyles.miniButton))
                    {
                        cell.boolValue = !building;
                        property.serializedObject.ApplyModifiedProperties();
                    }
                }
            }

            GUI.backgroundColor = oldBg;
            y += gridH + GridPad * 2f + spacing;

            // 说明行
            EditorGUI.LabelField(new Rect(x, y, w, line),
                "宽/深各 +1 格共享路缘需为 3 的倍数（2×2 / 5×2 / 5×5）", EditorStyles.miniLabel);

            EditorGUI.EndProperty();
        }

        private static void ResizeCells(SerializedProperty cellsProp, int oldW, int oldH, int newW, int newH)
        {
            bool[] old = new bool[oldW * oldH];
            for (int i = 0; i < old.Length; i++)
            {
                old[i] = cellsProp.arraySize > i && cellsProp.GetArrayElementAtIndex(i).boolValue;
            }

            cellsProp.arraySize = newW * newH;
            for (int z = 0; z < newH; z++)
            {
                for (int x = 0; x < newW; x++)
                {
                    int index = z * newW + x;
                    bool value = x < oldW && z < oldH ? old[z * oldW + x] : true;
                    cellsProp.GetArrayElementAtIndex(index).boolValue = value;
                }
            }
        }
    }
}
