using System;
using System.Linq;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private ResourceBalanceSaveHistory.SavedView savedView;

    private void RestoreViewState()
    {
        savedView = SaveGame.Instance?.GetComponent<ResourceBalanceSaveHistory>()?.View;
        if (savedView == null)
            return;

        if (ClusterManager.Instance != null && ClusterManager.Instance.WorldContainers.Any(container =>
            container != null && container.id == savedView.World && (container.IsDiscovered || container.id == worldId)))
            worldId = savedView.World;
        topic = Math.Max(0, Math.Min(4, savedView.Topic));
        if (Enum.IsDefined(typeof(BalanceFilter), savedView.Filter))
            balanceFilter = (BalanceFilter)savedView.Filter;
        if (!string.IsNullOrEmpty(savedView.Resource) && Enum.IsDefined(typeof(FlowUnit), savedView.Unit))
            selected = GameRecipes.CanonicalResource(new ResourceKey(savedView.Resource, (FlowUnit)savedView.Unit));
        includeGraphUtilities = savedView.GraphUtilities;
        expandColumns = savedView.ExpandedColumns;
        if (savedView.LedgerVersion < 2)
        {
            topic = 3;
            expandColumns = false;
            balanceFilter = BalanceFilter.All;
        }
        showPlants = savedView.ShowPlants;
        if (Enum.IsDefined(typeof(CalculatorMode), savedView.CalculatorMode))
            calculatorMode = (CalculatorMode)savedView.CalculatorMode;
        calculatorInputs = savedView.CalculatorInputs ??= new();

        if (savedView.Closed == null)
            return;
        foreach (var group in savedView.Closed)
        {
            if (group == null || group.World < 0 || string.IsNullOrEmpty(group.Type))
                continue;
            if (group.Site >= 0)
                collapsedRanchGroups.Add((group.World, group.Site, new Tag(group.Type)));
            else
                collapsedSources.Add((group.World, group.Type));
        }
    }

    private void RememberView()
    {
        if (savedView == null)
            return;
        savedView.LedgerVersion = 2;
        savedView.World = worldId;
        var current = view == View.Picker ? beforePicker : view;
        if (current != View.Quick) savedView.Tab = (int)current;
        savedView.Filter = (int)balanceFilter;
        savedView.Resource = selected?.Id ?? "";
        savedView.Unit = (int)(selected?.Unit ?? FlowUnit.Kilograms);
        savedView.GraphUtilities = includeGraphUtilities;
        savedView.ExpandedColumns = expandColumns;
        savedView.ShowPlants = showPlants;
        savedView.CalculatorMode = (int)calculatorMode;
    }

    private void RememberFolds()
    {
        if (savedView == null)
            return;
        savedView.Closed = collapsedSources.Select(group => new ResourceBalanceSaveHistory.ClosedGroup
            { World = group.World, Type = group.Type }).Concat(collapsedRanchGroups.Select(group =>
            new ResourceBalanceSaveHistory.ClosedGroup { World = group.World, Site = group.Site, Type = group.Species.ToString() })).ToList();
    }
}
