using System;
using UnityEngine;

public static class GameLoaded
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static async void CheckNormalLaunch()
    {
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--verify-normal-player") < 0) return;
        await Awaitable.NextFrameAsync();
        await Awaitable.NextFrameAsync();
        Debug.Log("Opt-in check: ordinary game reached its second frame.");
        Application.Quit(0);
    }
}
