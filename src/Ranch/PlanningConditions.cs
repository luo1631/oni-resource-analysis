using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Klei.AI;
using UnityEngine;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private static Room FindRoom(Component entity) => Game.Instance?.roomProber?.GetRoomOfGameObject(entity.gameObject);

    private readonly struct ModifierProjection
    {
        internal readonly IReadOnlyList<AttributeModifier> Removed;
        internal readonly IReadOnlyList<AttributeModifier> Added;

        internal ModifierProjection(IReadOnlyList<AttributeModifier> removed, IReadOnlyList<AttributeModifier> added)
        {
            Removed = removed;
            Added = added;
        }

        internal bool IsEmpty => Removed == null && Added == null;
    }

    private static float ProjectedDelta(AmountInstance amount, ModifierProjection projection = default,
        AttributeModifier baseline = null, AttributeModifier replaced = null) =>
        amount == null ? 0 : ProjectedValue(amount.deltaAttribute, projection, baseline, replaced);

    private static float ProjectedValue(AttributeInstance attribute, ModifierProjection projection,
        AttributeModifier baseline = null, AttributeModifier replaced = null)
    {
        if (projection.IsEmpty && replaced == null && (baseline == null || HasModifier(attribute, baseline)))
            return attribute.GetTotalValue();

        var modifiers = new List<AttributeModifier>(attribute.Modifiers.Count + 1);
        for (int index = 0; index < attribute.Modifiers.Count; index++)
        {
            var modifier = attribute.Modifiers[index];
            if (!ReferenceEquals(modifier, replaced) && projection.Removed?.Contains(modifier) != true)
                modifiers.Add(modifier);
        }

        if (projection.Added != null)
        {
            foreach (var modifier in projection.Added)
            {
                if (modifier.AttributeId == attribute.Id && !modifiers.Contains(modifier))
                    modifiers.Add(modifier);
            }
        }

        // The game removes the base modifier while a crop or coat waits at full growth.
        if (baseline != null && !modifiers.Contains(baseline))
            modifiers.Add(baseline);
        return AttributeInstance.GetTotalValue(attribute.Attribute, modifiers);
    }

    private static bool HasModifier(AttributeInstance attribute, AttributeModifier modifier)
    {
        for (int index = 0; index < attribute.Modifiers.Count; index++)
        {
            if (ReferenceEquals(attribute.Modifiers[index], modifier))
                return true;
        }
        return false;
    }

}
