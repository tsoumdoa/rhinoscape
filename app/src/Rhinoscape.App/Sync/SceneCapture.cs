using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Sync;

/// <summary>
/// <c>--save-scene</c> with <c>--pipe</c>: after every committed snapshot or delta, write the
/// recorded scene with Rhino's camera, viewport aspect and lighting (see docs/scene-file.md).
/// </summary>
public static class SceneCapture
{
    /// <summary>The path from <c>--save-scene</c>, or else from this variable (the plugin starts the app itself).</summary>
    public const string EnvironmentVariable = "RHINOSCAPE_SAVE_SCENE";

    public static SceneFileSaver Attach(ProtocolSceneSink remote, SceneRecorder recorder, string path, Action<string>? log = null)
    {
        var saver = new SceneFileSaver(path);
        if (log != null) saver.Log += log;
        remote.Committed += (_, _) =>
        {
            if (recorder.Commits == 0) return;
            saver.Save(recorder.Snapshot(remote.LatestRemoteCamera, remote.FrustumAspect, remote.DocumentEnvironment()));
        };
        return saver;
    }
}
