using System;
using System.IO;
using System.Threading;
using WzComparerR2.WzLib;

namespace WzComparerR2.SQLite
{
    internal static class WzNodeExporter
    {
        private const string CanvasName = "_Canvas";
        private const string CharacterName = "Character";
        private const string EffectName = "Effect";
        private const string ItemName = "Item";
        private const string MapName = "Map";
        private const string SoundName = "Sound";
        private const string StringName = "String";
        private const string UIName = "UI";
        private const string BodyTableName = "Body";
        private const string HeadTableName = "Head";

        internal static string GetTableName(Wz_Node root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            return root.Text == CanvasName && root.ParentNode != null
                ? GetName(root.ParentNode) + CanvasName
                : GetName(root);
        }

        internal static bool IsSplitRoot(Wz_Node root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            string name = GetName(root);
            return string.Equals(name, CharacterName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, ItemName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MapName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, SoundName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, StringName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, UIName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, EffectName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCharacterRoot(Wz_Node root)
        {
            return string.Equals(GetName(root), CharacterName, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetName(Wz_Node node)
        {
            string name = node.Text;
            if (name.EndsWith(".wz", StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - 3);
            if (name.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - 4);
            return name;
        }

        internal static void Traverse(Wz_Node root, Action<string, string, object> write, CancellationToken cancellationToken)
        {
            Traverse(root, (tableName, path, type, data) => write(path, type, data), cancellationToken, false);
        }

        internal static void Traverse(Wz_Node root, Action<string, string, string, object> write, CancellationToken cancellationToken,
            bool exportCanvas, Action<string> ensureTable = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (write == null) throw new ArgumentNullException(nameof(write));

            using var encoder = new PalettePngEncoder();
            string currentPath = root.Text;
            bool splitRoot = IsSplitRoot(root);
            bool characterRoot = IsCharacterRoot(root);
            try
            {
                // The selection names the table, but still needs extraction if it is an IMG.
                Visit(root, null, GetTableName(root), splitRoot);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new InvalidDataException($"Failed to export WZ node '{currentPath}': {ex.Message}", ex);
            }

            void Visit(Wz_Node node, string path, string tableName, bool splitChildren = false)
            {
                currentPath = path ?? root.Text;
                cancellationToken.ThrowIfCancellationRequested();
                object value = node.Value;
                if (path != null)
                {
                    string type = value switch
                    {
                        Wz_Png png when png.ActualPages > 1 => "Wz_PngMulti",
                        null => node.Nodes.Count == 0 ? "Null" : "Directory",
                        _ => value.GetType().Name
                    };
                    object data = node.Text == "_outlink" && value is string link
                        ? link.Replace(".img", string.Empty)
                        : WzValueConverter.Convert(value, encoder, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    write(tableName, path, type, data);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (value is not Wz_Image image)
                {
                    VisitChildren(node, path, tableName, splitChildren);
                    return;
                }

                bool alreadyExtracted = image.IsExtracted;
                try
                {
                    if (!alreadyExtracted && !image.TryExtract(out Exception error))
                        throw new InvalidDataException(error?.Message ?? "Image extraction failed.", error);

                    cancellationToken.ThrowIfCancellationRequested();
                    VisitChildren(image.Node, path, tableName, splitChildren);
                }
                finally
                {
                    if (!alreadyExtracted) image.Unextract();
                }
            }

            void VisitChildren(Wz_Node parent, string path, string tableName, bool splitChildren)
            {
                string prefix = path == null ? string.Empty : path + "/";
                foreach (Wz_Node child in parent.Nodes)
                {
                    if (child.Text == CanvasName)
                    {
                        if (exportCanvas)
                        {
                            // Export the _Canvas subtree to its own table, with paths relative to _Canvas.
                            Visit(child, null, GetTableName(child));
                            currentPath = path ?? root.Text;
                        }
                        continue;
                    }

                    if (splitChildren)
                    {
                        string childName = GetName(child);
                        if (characterRoot && childName.StartsWith("0000", StringComparison.Ordinal))
                        {
                            ensureTable?.Invoke(BodyTableName);
                            Visit(child, prefix + childName, BodyTableName);
                        }
                        else if (characterRoot && childName.StartsWith("0001", StringComparison.Ordinal))
                        {
                            ensureTable?.Invoke(HeadTableName);
                            Visit(child, prefix + childName, HeadTableName);
                        }
                        else
                        {
                            ensureTable?.Invoke(childName);
                            // Match exporting this child directly: paths are relative to the child.
                            Visit(child, null, childName);
                        }
                        currentPath = path ?? root.Text;
                        continue;
                    }

                    Visit(child, prefix + GetName(child), tableName);
                    currentPath = path ?? root.Text;
                }
            }
        }
    }
}