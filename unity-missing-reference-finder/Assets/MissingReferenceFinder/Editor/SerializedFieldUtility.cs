using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// <see cref="MissingReferenceBuildCheck"/> と <see cref="MaterialPropertyRepair"/> が使う、
    /// Serialize されたフィールドの型解決・UnityEvent の関数検証・マテリアルのプロパティ判定。
    /// </summary>
    internal static class SerializedFieldUtility
    {
        private static readonly Regex ArrayIndexRegex =
            new Regex(@"\[\d*\]", RegexOptions.Compiled);

        // Unity の SerializedProperty パス表記 "_list.Array.data[3]" → "_list[3]"
        private static readonly Regex ArrayDataRegex =
            new Regex(@"\.Array\.data\[", RegexOptions.Compiled);

        /// <summary>PersistentListenerMode の値 (UnityEngine.Events.PersistentListenerMode と同じ並び)。</summary>
        public const int ModeEventDefined = 0;
        public const int ModeVoid = 1;
        public const int ModeObject = 2;
        public const int ModeInt = 3;
        public const int ModeFloat = 4;
        public const int ModeString = 5;
        public const int ModeBool = 6;

        /// <summary>シェーダーが見つからないときにマテリアルへ割り当てられるシェーダー名。</summary>
        private const string ErrorShaderName = "Hidden/InternalErrorShader";

        // ------------------------------------------------------------------
        // 参照
        // ------------------------------------------------------------------

        /// <summary>参照先の ID が残っているのに解決できない (= Missing) か。None (未設定) は false。</summary>
        public static bool IsMissingReference(SerializedProperty property)
        {
            // objectReferenceValue は参照先のアセットを読み込むので、ID を先に見る
            return property != null &&
                   property.propertyType == SerializedPropertyType.ObjectReference &&
                   HasReferenceId(property) &&
                   property.objectReferenceValue == null;
        }

        // Unity 6.4 で参照先の ID が int (instanceID) から EntityId に変わり、6.5 で int 版の API が使えなくなった

        /// <summary>参照先の ID が残っているか (参照先が存在するかは問わない)。</summary>
        private static bool HasReferenceId(SerializedProperty property)
        {
#if UNITY_6000_4_OR_NEWER
            return property.objectReferenceEntityIdValue != EntityId.None;
#else
            return property.objectReferenceInstanceIDValue != 0;
#endif
        }

        /// <summary>参照先の ID からファイル上の GUID を引く。参照先が存在しなくても引ける。</summary>
        public static bool TryGetReferenceGuid(SerializedProperty property, out string guid)
        {
#if UNITY_6000_4_OR_NEWER
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(property.objectReferenceEntityIdValue, out guid, out long _);
#else
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(property.objectReferenceInstanceIDValue, out guid, out long _);
#endif
        }

        // ------------------------------------------------------------------
        // フィールドの型
        // ------------------------------------------------------------------

        /// <summary>"_entries[1]._material" / "_entries.Array.data[1]._material" → "_entries[1]._material"</summary>
        public static string ToDisplayPath(string propertyPath)
        {
            return ArrayDataRegex.Replace(propertyPath, "[");
        }

        /// <summary>
        /// <paramref name="rootType"/> から "_entries[1]._material" のようなパスをフィールド定義に沿って辿り、
        /// 末尾フィールドの型 (配列 / List は要素型) を返す。辿れない場合は null。
        /// </summary>
        public static Type GetFieldType(Type rootType, string propertyPath)
        {
            if (rootType == null || string.IsNullOrEmpty(propertyPath))
            {
                return null;
            }

            var currentType = rootType;
            foreach (var segment in ToDisplayPath(propertyPath).Split('.'))
            {
                var fieldName = ArrayIndexRegex.Replace(segment, string.Empty);
                var field = FindField(currentType, fieldName);
                if (field == null)
                {
                    return null;
                }

                currentType = GetElementType(field.FieldType);
            }

            return currentType;
        }

        private static FieldInfo FindField(Type type, string fieldName)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (; type != null && type != typeof(object); type = type.BaseType)
            {
                var field = type.GetField(fieldName, flags);
                if (field != null)
                {
                    return field;
                }
            }

            return null;
        }

        private static Type GetElementType(Type type)
        {
            if (type.IsArray)
            {
                return type.GetElementType();
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                return type.GetGenericArguments()[0];
            }

            return type;
        }

        /// <summary>"_entries[1]._material" → "Entries [1] > Material" のように Inspector の見た目に近づける。</summary>
        public static string NicifyPropertyPath(string propertyPath)
        {
            var builder = new StringBuilder();
            foreach (var segment in ToDisplayPath(propertyPath).Split('.'))
            {
                if (builder.Length > 0)
                {
                    builder.Append(" > ");
                }

                var indexMatch = ArrayIndexRegex.Match(segment);
                var name = ArrayIndexRegex.Replace(segment, string.Empty);
                builder.Append(ObjectNames.NicifyVariableName(name));
                if (indexMatch.Success)
                {
                    builder.Append(' ').Append(indexMatch.Value);
                }
            }

            return builder.ToString();
        }

        // ------------------------------------------------------------------
        // UnityEvent
        // ------------------------------------------------------------------

        /// <summary>UnityEvent の永続的な呼び出し 1 件 (Inspector の 1 行) の内容。</summary>
        public struct PersistentCallData
        {
            /// <summary>呼び出し先オブジェクトの型。解決できない場合は null。</summary>
            public Type TargetType;

            public string MethodName;

            /// <summary>PersistentListenerMode。不明な場合は -1。</summary>
            public int Mode;

            /// <summary>Mode が Object の場合の引数型 (m_Arguments.m_ObjectArgumentAssemblyTypeName)。</summary>
            public string ObjectArgumentTypeName;

            /// <summary>UnityEvent フィールドの型 (Mode が EventDefined の場合の引数型の決定に使う)。不明な場合は null。</summary>
            public Type EventType;
        }

        /// <summary>
        /// 呼び出し先の関数が見つからない (Inspector で「&lt;Missing 型名.関数名&gt;」と表示される) かを判定する。
        /// 呼び出し先が未設定、関数名が空、型や引数を判定できない場合は false (= 報告しない)。
        /// 判定方法は Unity の UnityEventBase.FindMethod と同じく、Mode から引数型を決めて
        /// <see cref="UnityEventBase.GetValidMethodInfo(Type,string,Type[])"/> で探す。
        /// </summary>
        public static bool IsMissingFunction(in PersistentCallData call)
        {
            if (call.TargetType == null || string.IsNullOrEmpty(call.MethodName))
            {
                return false;
            }

            var argumentTypes = GetArgumentTypes(call);
            if (argumentTypes == null)
            {
                return false;
            }

            try
            {
                return UnityEventBase.GetValidMethodInfo(call.TargetType, call.MethodName, argumentTypes) == null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>"Foo.Bar (int)" のような表示用の関数シグネチャ。</summary>
        public static string DescribeFunction(in PersistentCallData call)
        {
            var typeName = call.TargetType != null ? call.TargetType.Name : "?";
            var argumentTypes = GetArgumentTypes(call);
            string arguments;
            if (argumentTypes == null)
            {
                arguments = "?";
            }
            else if (argumentTypes.Length == 0)
            {
                arguments = "引数なし";
            }
            else
            {
                var names = new string[argumentTypes.Length];
                for (var i = 0; i < argumentTypes.Length; i++)
                {
                    names[i] = argumentTypes[i].Name;
                }

                arguments = string.Join(", ", names);
            }

            var modeLabel = call.Mode == ModeEventDefined ? " / Dynamic (イベントの引数を渡す)" : string.Empty;
            return $"{typeName}.{call.MethodName} ({arguments}{modeLabel})";
        }

        private static Type[] GetArgumentTypes(in PersistentCallData call)
        {
            switch (call.Mode)
            {
                case ModeEventDefined:
                    return GetEventArgumentTypes(call.EventType);
                case ModeVoid:
                    return Type.EmptyTypes;
                case ModeObject:
                {
                    // UnityEventBase.FindMethod(PersistentCall) と同じく、型を解決できなければ UnityEngine.Object とみなす
                    Type argumentType = null;
                    if (!string.IsNullOrEmpty(call.ObjectArgumentTypeName))
                    {
                        argumentType = Type.GetType(call.ObjectArgumentTypeName, false);
                    }

                    return new[] { argumentType ?? typeof(Object) };
                }
                case ModeInt:
                    return new[] { typeof(int) };
                case ModeFloat:
                    return new[] { typeof(float) };
                case ModeString:
                    return new[] { typeof(string) };
                case ModeBool:
                    return new[] { typeof(bool) };
                default:
                    return null;
            }
        }

        /// <summary>UnityEvent&lt;T0, ...&gt; の型引数。UnityEvent (引数なし) は空配列、判定できない場合は null。</summary>
        private static Type[] GetEventArgumentTypes(Type eventType)
        {
            for (var type = eventType; type != null && type != typeof(object); type = type.BaseType)
            {
                if (type == typeof(UnityEvent))
                {
                    return Type.EmptyTypes;
                }

                if (!type.IsGenericType)
                {
                    continue;
                }

                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(UnityEvent<>) || definition == typeof(UnityEvent<,>) ||
                    definition == typeof(UnityEvent<,,>) || definition == typeof(UnityEvent<,,,>))
                {
                    return type.GetGenericArguments();
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // Material
        // ------------------------------------------------------------------

        /// <summary>
        /// マテリアルの保存済みプロパティを現在のシェーダーが使っていないか。
        /// シェーダーを切り替えると旧シェーダーのプロパティが残り続けるが、Inspector に表示されず描画にも使われない。
        /// シェーダーが無い / エラーシェーダーの場合は判定できないので false。
        /// </summary>
        public static bool IsUnusedMaterialProperty(Material material, string propertyName)
        {
            var shader = material != null ? material.shader : null;
            if (shader == null || shader.name == ErrorShaderName || string.IsNullOrEmpty(propertyName))
            {
                return false;
            }

            return shader.FindPropertyIndex(propertyName) < 0;
        }

        /// <summary>シェーダー側で [HideInInspector] が付いていて Inspector に表示されないプロパティか (例: URP の _MainTex)。</summary>
        public static bool IsHiddenMaterialProperty(Material material, string propertyName)
        {
            var shader = material != null ? material.shader : null;
            if (shader == null || string.IsNullOrEmpty(propertyName))
            {
                return false;
            }

            var index = shader.FindPropertyIndex(propertyName);
            return index >= 0 &&
                   (shader.GetPropertyFlags(index) & UnityEngine.Rendering.ShaderPropertyFlags.HideInInspector) != 0;
        }

        /// <summary>
        /// ログやウィンドウに出すプロパティ名。Inspector に表示されるプロパティは、シェーダーで付けられた表示名
        /// (例: "_BumpMap" → "Normal Map") を返す。Inspector に表示されないプロパティ (HideInInspector /
        /// 現在のシェーダーに無い) は表示名を見ても探せないので、プロパティ名のまま返す。
        /// 独自の Inspector (ShaderGUI) を持つシェーダーは、Inspector 上のラベルがシェーダーの表示名と異なる場合がある
        /// (例: URP/Lit の "_BaseMap" は表示名が "Albedo"、Inspector 上は "Base Map")。
        /// </summary>
        public static string GetMaterialPropertyLabel(Material material, string propertyName)
        {
            var shader = material != null ? material.shader : null;
            if (shader == null || string.IsNullOrEmpty(propertyName))
            {
                return propertyName;
            }

            var index = shader.FindPropertyIndex(propertyName);
            if (index < 0 || (shader.GetPropertyFlags(index) & UnityEngine.Rendering.ShaderPropertyFlags.HideInInspector) != 0)
            {
                return propertyName;
            }

            var displayName = shader.GetPropertyDescription(index);
            return string.IsNullOrEmpty(displayName) ? propertyName : displayName;
        }
    }
}
