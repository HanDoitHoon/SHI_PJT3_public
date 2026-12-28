// The asset-tag photo taken by the app itself (the HoloLens photo/video camera, holograms off),
// so a tag can be read without casting the view to the laptop: casting held the microphone.
//   AppPhoto.Take(this, jpg => ...)  -> JPEG bytes, or null when the camera is not there / busy
// Needs the WebCam capability (Player Settings > Publishing > Capabilities).
using System;
using System.Linq;
using UnityEngine;
using UnityEngine.Windows.WebCam;

namespace HoloClassroom
{
    public static class AppPhoto
    {
        const int MaxWidth = 1920;               // ~1080p: the tag's print reads well, the JPEG stays < 1 MB
        static bool busy;

        public static void Take(Action<byte[]> done)
        {
            if (busy) { done(null); return; }
            busy = true;
            void Finish(byte[] jpg) { busy = false; done(jpg); }
            try
            {
                var res = PhotoCapture.SupportedResolutions
                    .Where(r => r.width <= MaxWidth).OrderByDescending(r => r.width * r.height).FirstOrDefault();
                if (res.width == 0) res = PhotoCapture.SupportedResolutions.OrderBy(r => r.width).FirstOrDefault();
                if (res.width == 0) { Debug.LogWarning("[Photo] no camera"); Finish(null); return; }
                PhotoCapture.CreateAsync(false, cap =>          // false: no holograms in the picture
                {
                    if (cap == null) { Finish(null); return; }
                    var p = new CameraParameters
                    {
                        hologramOpacity = 0f,
                        cameraResolutionWidth = res.width,
                        cameraResolutionHeight = res.height,
                        pixelFormat = CapturePixelFormat.BGRA32,
                    };
                    cap.StartPhotoModeAsync(p, started =>
                    {
                        if (!started.success) { cap.Dispose(); Finish(null); return; }
                        cap.TakePhotoAsync((taken, frame) =>
                        {
                            byte[] jpg = null;
                            try
                            {
                                if (taken.success)
                                {
                                    var tex = new Texture2D(res.width, res.height, TextureFormat.BGRA32, false);
                                    try
                                    {
                                        frame.UploadImageDataToTexture(tex);
                                        jpg = tex.EncodeToJPG(88);
                                    }
                                    finally { UnityEngine.Object.Destroy(tex); }
                                }
                            }
                            finally { frame?.Dispose(); }
                            cap.StopPhotoModeAsync(_ => { cap.Dispose(); Finish(jpg); });
                        });
                    });
                });
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Photo] {e.GetType().Name}: {e.Message}");
                Finish(null);
            }
        }
    }
}
