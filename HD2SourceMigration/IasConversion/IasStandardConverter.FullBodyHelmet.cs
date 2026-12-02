namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
	private sealed record HelmetPart(ulong Archive, IasRoute Route, IasTargetSlot Slot, PublishedUnit Input);

	private static IEnumerable<HelmetPart> SelectHelmetParts(IReadOnlyList<HelmetPart> parts, string hostBody)
	{
		var slots = SelectOutfitSlots(parts.Select(part => (part.Slot, part.Input.Hidden)), hostBody).ToHashSet();
		return parts.Where(part => slots.Contains(part.Slot) && !part.Input.Hidden);
	}

	internal static IEnumerable<IasTargetSlot> SelectOutfitSlots(IEnumerable<(IasTargetSlot Slot, bool Hidden)> parts, string hostBody)
	{
		var rows = parts.ToArray();
		if (hostBody == "Any")
		{
			// A shared helmet shows one outfit on both body types, including slots the author hid.
			hostBody = rows.Where(row => !row.Hidden && row.Slot.Body != "Any")
				.Select(row => row.Slot.Body).OrderBy(body => body == "Stocky" ? 0 : 1).FirstOrDefault() ?? "Any";
		}
		foreach (var cell in rows.GroupBy(part => part.Slot.Cell))
		{
			var variant = cell.Any(part => part.Slot.Body == hostBody) ? hostBody : "Any";
			foreach (var part in cell.Where(part => !part.Hidden && part.Slot.Body == variant))
				yield return part.Slot;
		}
	}

	internal static IEnumerable<(string Name, IasRoute[] Body, IasRoute[] Head)> FullBodyChoices(
		IasPackagePlan body, IasPackagePlan head)
	{
		// All model options replace the same helmet Unit. Each selectable combination needs a complete copy.
		var groups = body.Groups.Concat(head.Groups);
		IEnumerable<IasOption[]> choices = new[] { Array.Empty<IasOption>() };
		foreach (var group in groups)
			choices = choices.SelectMany(prefix => group.Options.Select(option => prefix.Append(option).ToArray()));
		foreach (var choice in choices)
			yield return (string.Join(" / ", choice.Select(option => option.Name)),
				body.Base.Concat(choice.Take(body.Groups.Count).SelectMany(option => option.Routes)).ToArray(),
				head.Base.Concat(choice.Skip(body.Groups.Count).SelectMany(option => option.Routes)).ToArray());
	}
}
