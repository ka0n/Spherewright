using Spherewright.Contracts.Errors;

namespace Spherewright.Plugin.Game;

internal sealed partial class TestWorldCoordinator
{
    internal static BridgeError? ValidateMainMenuReady()
    {
        var hasGameObject = GameMain.data is not null || GameMain.isRunning || DSPGame.Game != null;
        if (hasGameObject && !DSPGame.IsMenuDemo)
        {
            return BridgeError.Create(
                BridgeErrorCodes.ActionRejected,
                "A Spherewright-owned new world can only be created with no loaded or loading game.",
                false,
                "Return to the main menu without loading a save, then retry.");
        }

        var modelArray = LDB.models?.modelArray;
        if (!VFPreload.done
            || !VFPreload.dbDone
            || modelArray is null
            || modelArray.Length == 0)
        {
            return BridgeError.Create(
                BridgeErrorCodes.BridgeNotReady,
                "DSP prototype and model preloading has not completed yet.",
                true,
                "Wait for the DSP startup preload to finish, then retry.");
        }

        if (UIRoot.instance is null
            || UIRoot.instance.uiMainMenu is null
            || !UIRoot.instance.uiMainMenu.active
            || UnityEngine.Object.FindObjectOfType<GameLoader>() != null)
        {
            return BridgeError.Create(
                BridgeErrorCodes.BridgeNotReady,
                "The DSP main menu is still initializing or another game loader is active.",
                true,
                "Wait for the main menu to finish loading, then retry.");
        }

        return null;
    }
}
