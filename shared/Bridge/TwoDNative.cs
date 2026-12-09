using System;
using System.Runtime.InteropServices;
using System.Text;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // P/Invoke surface of HENGINETwoD.dll (Bridge/twod/hengine_twod.cpp), the PAINT window's
    // raster engine. The handle is an opaque canvas pointer; the UI thread owns it.
    public static class TwoDNative
    {
        const string Dll = "HENGINETwoD.dll";

        [DllImport(Dll)] public static extern IntPtr TwoD_Create(int width, int height);
        [DllImport(Dll)] public static extern void TwoD_Destroy(IntPtr h);
        [DllImport(Dll)] public static extern void TwoD_GetSize(IntPtr h, out int w, out int hh);

        [DllImport(Dll)] public static extern void TwoD_SetBrush(IntPtr h, float size, float hardness, float opacity, float spacing,
                                                                 float r, float g, float b, int eraser);
        [DllImport(Dll)] public static extern void TwoD_BeginStroke(IntPtr h, float x, float y, float pressure);
        [DllImport(Dll)] public static extern void TwoD_StrokeTo(IntPtr h, float x, float y, float pressure);
        [DllImport(Dll)] public static extern void TwoD_EndStroke(IntPtr h);
        [DllImport(Dll)] public static extern int TwoD_FloodFill(IntPtr h, int x, int y, float tolerance);

        [DllImport(Dll)] public static extern int TwoD_GetLayerCount(IntPtr h);
        [DllImport(Dll)] public static extern int TwoD_GetActiveLayer(IntPtr h);
        [DllImport(Dll)] public static extern void TwoD_SetActiveLayer(IntPtr h, int i);
        [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int TwoD_GetLayerInfo(IntPtr h, int i, StringBuilder name, int nameLen, out float opacity, out int visible);
        [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int TwoD_AddLayer(IntPtr h, string? name);
        [DllImport(Dll)] public static extern int TwoD_DeleteLayer(IntPtr h, int i);
        [DllImport(Dll)] public static extern int TwoD_MoveLayer(IntPtr h, int from, int to);
        [DllImport(Dll)] public static extern int TwoD_SetLayerProps(IntPtr h, int i, float opacity, int visible, int recordUndo);
        [DllImport(Dll)] public static extern int TwoD_CommitLayerProps(IntPtr h, int i, float oldOpacity, int oldVisible, float opacity, int visible);
        [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int TwoD_RenameLayer(IntPtr h, int i, string name);
        [DllImport(Dll)] public static extern int TwoD_ClearLayer(IntPtr h, int i);

        [DllImport(Dll)] public static extern int TwoD_Undo(IntPtr h);
        [DllImport(Dll)] public static extern int TwoD_Redo(IntPtr h);
        [DllImport(Dll)] public static extern void TwoD_GetHistory(IntPtr h, out int undoCount, out int redoCount);

        [DllImport(Dll)] public static extern int TwoD_TakeDirtyRect(IntPtr h, int[] rect4);
        [DllImport(Dll)] public static extern void TwoD_Composite(IntPtr h, IntPtr outBgra, int stride, int x, int y, int w, int hh, int checker);
        [DllImport(Dll)] public static extern int TwoD_SampleColor(IntPtr h, int x, int y, float[] rgba);

        // document load/save (PaintDocument)
        [DllImport(Dll)] public static extern IntPtr TwoD_CreateBlank(int width, int height);
        [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int TwoD_AppendLayer(IntPtr h, string name, byte[] straightRgba, float opacity, int visible);
        [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int TwoD_AppendLayerRaw(IntPtr h, string name, byte[] premulRgba, float opacity, int visible);
        [DllImport(Dll)] public static extern int TwoD_ReadLayerRaw(IntPtr h, int i, byte[] premulRgba);
    }
}
