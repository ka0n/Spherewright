namespace Spherewright.Plugin.Game;

internal sealed partial class NormalGameActionCoordinator
{
    private const long FlightLaunchTimeoutTicks = 3600;
    private const long MinimumFlightTimeoutTicks = 216000;

    private static bool FlightLaunchTimedOut(ActionRecord action, long gameTick) =>
        gameTick > FlightWatchdogStart(action) + FlightLaunchTimeoutTicks;

    private static bool FlightTimedOut(ActionRecord action, long gameTick) =>
        gameTick > FlightWatchdogStart(action) + Math.Max(MinimumFlightTimeoutTicks, action.Plan.EstimatedTicks * 6L);

    private static long FlightWatchdogStart(ActionRecord action) =>
        action.FlightControlStartedAtGameTick ?? action.StartedAtGameTick;
}
