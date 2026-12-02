using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Wizard;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void WizardInvalidationRevokesDownstreamReachability()
    {
        foreach (var embedded in new[] { false, true })
        foreach (var mode in new[] { InstallerMode.FullInstallation, InstallerMode.AndrewUpdateOnly })
        {
            var state = new WizardState();
            state.SetMode(mode);
            if (embedded) state.BeginCompanionWorkflow();
            var inputs = state.Route.Where(step => step is WizardStep.Disclaimer or WizardStep.Simulator or WizardStep.ZipFolder).ToArray();
            foreach (var input in inputs)
            {
                while (state.MoveNext()) { }
                if (!state.NavigateTo(input)) throw new InvalidOperationException("Could not navigate back to input");
                state.InvalidateAfter(input);
                var index = state.Route.ToList().IndexOf(input);
                if (state.CurrentStep != input || state.FurthestReachedStep != input ||
                    state.Route.Skip(index + 1).Any(state.CanNavigateTo))
                    throw new InvalidOperationException("Input change retained a downstream step");
                if (state.NavigateTo(WizardStep.Installation)) throw new InvalidOperationException("Invalidated review remained reachable");
            }
        }
        var fresh = new WizardState();
        fresh.InvalidateAfter(WizardStep.ZipFolder);
        if (fresh.CurrentStep != WizardStep.Disclaimer || fresh.CanNavigateTo(WizardStep.ZipFolder))
            throw new InvalidOperationException("Invalidation granted new reachability");
    }
}
