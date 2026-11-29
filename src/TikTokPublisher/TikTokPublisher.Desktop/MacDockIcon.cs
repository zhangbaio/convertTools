using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;

namespace TikTokPublisher.Desktop;

[SupportedOSPlatform("macos")]
internal static class MacDockIcon
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    public static void Apply()
    {
        // dotnet run launches an apphost without a bundle icon. AppKit owns the Dock tile.
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://TikTokPublisher.Desktop/Assets/tiktok-shortdrama-logo.png"));
            using var png = new MemoryStream();
            stream.CopyTo(png);
            var data = SendBytes(objc_getClass("NSData"), sel_registerName("dataWithBytes:length:"),
                png.GetBuffer(), (nuint)png.Length);
            var image = SendObject(Send(objc_getClass("NSImage"), sel_registerName("alloc")),
                sel_registerName("initWithData:"), data);
            if (image == 0) throw new InvalidDataException("AppKit could not decode the Dock icon.");
            try
            {
                var app = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
                SetObject(app, sel_registerName("setApplicationIconImage:"), image);
            }
            finally { Release(image, sel_registerName("release")); }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("设置 macOS Dock 图标失败：{0}", ex.Message);
        }
    }

    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint obj, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObject(nint obj, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendBytes(nint obj, nint selector, byte[] bytes, nuint length);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetObject(nint obj, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void Release(nint obj, nint selector);
}
