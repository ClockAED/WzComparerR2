using System;
using System.IO;
using System.Threading;
using WzComparerR2.WzLib;

namespace WzComparerR2.SQLite
{
    internal static class WzNodeExporter
    {
        private const string CanvasName = "_Canvas";

        internal static string GetTableName(Wz_Node root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            return root.Text == CanvasName && root.ParentNode != null
                ? GetName(root.ParentNode) + CanvasName
                : GetName(root);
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
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (write == null) throw new ArgumentNullException(nameof(write));

            using var encoder = new PalettePngEncoder();
            string currentPath = root.Text;
            try
            {
                // The selection names the table, but still needs extraction if it is an IMG.
                Visit(root, null);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new InvalidDataException($"Failed to export WZ node '{currentPath}': {ex.Message}", ex);
            }

            void Visit(Wz_Node node, string path)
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
                    write(path, type, data);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (value is not Wz_Image image)
                {
                    VisitChildren(node, path);
                    return;
                }

                bool alreadyExtracted = image.IsExtracted;
                try
                {
                    if (!alreadyExtracted && !image.TryExtract(out Exception error))
                        throw new InvalidDataException(error?.Message ?? "Image extraction failed.", error);

                    cancellationToken.ThrowIfCancellationRequested();
                    VisitChildren(image.Node, path);
                }
                finally
                {
                    if (!alreadyExtracted) image.Unextract();
                }
            }

            void VisitChildren(Wz_Node parent, string path)
            {
                string prefix = path == null ? string.Empty : path + "/";
                foreach (Wz_Node child in parent.Nodes)
                {
                    if (child.Text == CanvasName) continue;
                    Visit(child, prefix + GetName(child));
                    currentPath = path ?? root.Text;
                }
            }
        }
    }
}