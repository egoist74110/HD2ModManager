namespace HD2ModCore.Domain;

/// <summary>Apply source-authored outfit and accessory switches to the same section state the compiler consumes.</summary>
public static class AuthoredVisibility
{
	public static VpkWardrobeState Set(IReadOnlyList<SectionGroup> groups, SectionGroup selected,
		VpkWardrobeState state, bool enabled)
	{
		var authored = groups.Where(g => g.Source == SectionGroupSource.MaterialMorph).ToArray();
		bool Active(SectionGroup group) => group.Members.Any(t => t.Sections.Any(i => !state.IsDisabled(t.Unit, i)));
		static IEnumerable<(string Unit, int Index)> Members(SectionGroup group) =>
			group.Members.SelectMany(t => t.Sections.Select(i => (t.Unit, i)));
		var blocked = new HashSet<(string, int)>();
		if (selected.ExclusiveGroup != null)
		{
			if (!enabled) return state;
			var alternatives = authored.Where(g => g.ExclusiveGroup == selected.ExclusiveGroup).ToArray();
			var old = alternatives.Where(Active).SelectMany(Members).ToHashSet();
			foreach (var item in authored.Where(g => g.ExclusiveGroup == null))
			{
				var previous = Members(item).Where(old.Contains).ToArray();
				if (previous.Length != 0 && previous.All(p => state.IsDisabled(p.Unit, p.Index)))
					blocked.UnionWith(Members(item));
			}
			foreach (var other in alternatives.Where(g => g.EffectiveId != selected.EffectiveId))
				foreach (var target in other.Members)
					state = state.SetSectionsEnabled(target.Unit, target.Sections, false);
		}
		else if (enabled)
		{
			foreach (var inactive in authored.Where(g => g.ExclusiveGroup != null && !Active(g)))
				blocked.UnionWith(Members(inactive));
		}
		foreach (var target in selected.Members)
		{
			var visible = target.Sections.Where(i => !blocked.Contains((target.Unit, i))).ToArray();
			state = state.SetSectionsEnabled(target.Unit, visible, enabled);
			if (enabled && visible.Length != target.Sections.Count)
				state = state.SetSectionsEnabled(target.Unit, target.Sections.Except(visible).ToArray(), false);
		}
		return state;
	}
}
