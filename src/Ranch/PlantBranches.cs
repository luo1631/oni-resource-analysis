using System.Collections.Generic;

namespace OniResourceBalance;

internal static class PlantBranches
{
    internal static bool HasDirectCrop(KPrefabID plant) =>
        plant.GetDef<PlantBranchGrower.Def>() == null || plant.TryGetComponent<Harvestable>(out _);

    internal static KPrefabID FindRoot(KPrefabID branch)
    {
        var root = branch.GetSMI<SeaTreeBranch.Instance>()?.Root ??
            branch.GetSMI<PlantBranch.Instance>()?.GetTrunk()?.gameObject;
        return root != null ? root.GetComponent<KPrefabID>() : null;
    }

    internal static IEnumerable<KPrefabID> Read(KPrefabID root)
    {
        if (root.GetSMI<SeaTreeRoot.Instance>() is { } seaTree)
        {
            var seen = new HashSet<int>();
            for (var branch = seaTree.Branch; branch != null && seen.Add(branch.GetInstanceID());
                branch = branch.GetSMI<SeaTreeBranch.Instance>()?.Branch)
            {
                if (branch.TryGetComponent<KPrefabID>(out var identity) && !identity.HasTag(GameTags.Dead))
                    yield return identity;
            }
        }
        else if (root.GetSMI<PlantBranchGrower.Instance>() is { } tree)
        {
            for (int index = 0; index < tree.BranchPositionCount; index++)
            {
                var branch = tree.GetBranch(index);
                if (branch != null && branch.TryGetComponent<KPrefabID>(out var identity) && !identity.HasTag(GameTags.Dead))
                    yield return identity;
            }
        }
    }
}
