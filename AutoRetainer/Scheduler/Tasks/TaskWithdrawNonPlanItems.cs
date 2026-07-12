using AutoRetainer.Internal.InventoryManagement;
using AutoRetainer.Scheduler.Handlers;
using AutoRetainerAPI.Configuration;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using ECommons.ExcelServices;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoRetainer.Scheduler.Tasks;

/// <summary>
/// Withdraws items from the retainer's inventory that do not match the assigned entrust plan.
/// Complements RecursivelyReverseEntrustItems (which withdraws items that *do* match the plan).
///
/// Behavior:
/// - <c>plan.Duplicates</c> enabled: Nothing is withdrawn.
/// - <c>EntrustItemsAmountToKeep</c>: If the player has fewer of a plan item than the keep amount,
///   the shortfall is withdrawn from the retainer first. Inventory full during this phase stops all processing.
/// - Non-plan items: Everything remaining on the retainer that doesn't match the plan by item ID or
///   category is withdrawn. Inventory full during this phase skips the item and continues.
/// - <c>plan.ExcludeProtected</c> and <c>CabinetManager</c> exclusions apply to non-plan items.
/// - <c>C.MaxWithdrawNonPlanItemsPerRetainer</c> caps total withdrawals per retainer across both phases.
/// </summary>
internal static unsafe class TaskWithdrawNonPlanItems
{
	/// <summary>
	/// Running count of items withdrawn from the current retainer. Resets when moving to the next retainer.
	/// Used to cap the number of items withdrawn to <c>C.MaxWithdrawNonPlanItemsPerRetainer</c>.
	/// </summary>
	internal static int ItemsWithdrawnThisRetainer = 0;

	/// <summary>
	/// Enqueues the withdraw-non-plan-items task sequence for the given entrust plan.
	/// Reuses shared state from TaskEntrustDuplicates (WasOpen, CapturedInventoryState).
	/// </summary>
	public static void EnqueueNew(EntrustPlan plan)
	{
		// If the plan has duplicates enabled, no items are eligble to be withdrawn.
		if (plan.Duplicates)
		{
			InternalLog.Debug($"[TWNI] Duplicates mode enabled for plan \"{plan.Name}\", skipping withdrawal.");
			return;
		}

		// Build allowed sets to avoid recomputing on each iteration.
		var allowedItems = new HashSet<uint>(plan.EntrustItems);
		var allowedCategories = new HashSet<uint>(plan.EntrustCategories.Select(c => c.ID));
		var shortfalls = ComputeShortfalls(plan);

		P.TaskManager.Enqueue((System.Action)(() =>
		{
			TaskEntrustDuplicates.WasOpen = false;
			ItemsWithdrawnThisRetainer = 0;
		}), "Reset state");
		P.TaskManager.Enqueue(() => TryGetAddonByName<AtkUnitBase>("SelectString", out var addon) && IsAddonReady(addon), "Wait SelectString ready");
		P.TaskManager.Enqueue(() => WithdrawNonPlanItems(plan, allowedItems, allowedCategories, shortfalls), $"Withdraw non-plan items ({plan.Guid} | {plan.Name})", new(timeLimitMS: 60 * 60 * 1000));
		P.TaskManager.Enqueue(() => !TaskEntrustDuplicates.WasOpen || TaskVendorItems.CloseInventory() == true);
	}

	/// <summary>
	/// Main recursive loop. Iterates the retainer inventory, first satisfying amount-to-keep shortfalls,
	/// then withdrawing any items not in the allowed set.
	/// </summary>
	private static bool? WithdrawNonPlanItems(EntrustPlan plan, HashSet<uint> allowedItems, HashSet<uint> allowedCategories, Dictionary<uint, int> shortfalls)
	{
		try
		{
			var s = Data.GetIMSettings();

			// Handle partial-stack withdrawl dialog.
			if (TryGetAddonByName<AtkUnitBase>("InputNumeric", out var numeric))
			{
				if (IsAddonReady(numeric))
				{
					var maxAmount = numeric->AtkValues[3].UInt;
					var result = Math.Clamp(TaskEntrustDuplicates.RequestEntrustQuantity, 1, maxAmount);
					if (EzThrottler.Throttle("EntrustItemInputNumeric", 200))
					{
						InternalLog.Information($"[TWNI] Processing input numeric: {result} (max: {maxAmount})");
						Callback.Fire(numeric, true, (int)result);
					}
				}
				return false;
			}

			// Inventory timeout / stuck detection
			if (!EzThrottler.Check("InventoryTimeout") && Utils.GetCapturedInventoryState(Utils.RetainerInventories).SequenceEqual(TaskEntrustDuplicates.CapturedInventoryState))
			{
				return false;
			}

			// Throttle to avoid spamming item commands
			if (!EzThrottler.Check("EntrustItem") || !EzThrottler.Throttle("EntrustItem", Utils.GenerateRandomDelay()))
			{
				return false;
			}

			InternalLog.Debug($"[TWNI] Plan \"{plan.Name}\" allows {allowedItems.Count} item IDs and {allowedCategories.Count} categories.");

			foreach (var type in Utils.RetainerInventories)
			{
				var inv = InventoryManager.Instance()->GetInventoryContainer(type);
				for (var i = 0; i < inv->Size; i++)
				{
					var item = inv->GetInventorySlot(i);
					if (item->ItemId == 0) continue;

					var numberToWithdraw = 0;

					if (shortfalls.TryGetValue(item->ItemId, out var shortfall))
					{
						// Withdraw plan items with amount-to-keep shortfall
						var canFit = Utils.GetAmountThatCanFit(Utils.PlayerInvetories, item->ItemId,
						    item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), out _);

						numberToWithdraw = (int)Math.Min(Math.Min(item->Quantity, shortfall), canFit);
						if (numberToWithdraw <= 0) continue;

						InternalLog.Debug($"[TWNI] Withdrawing from slot {i}/{type}: {ExcelItemHelper.GetName(item->ItemId, true)} x{numberToWithdraw} (AmountToKeep shortfall={shortfall})");

						// Update shortfall list with planed withdraw
						shortfalls[item->ItemId] -= numberToWithdraw;
						if (shortfalls[item->ItemId] <= 0)
							shortfalls.Remove(item->ItemId);
					}
					else
					{
						// If item matches plan by ID or category, skip it
						if (allowedItems.Contains(item->ItemId)) continue;
						var itemSheet = ExcelItemHelper.Get(item->ItemId);
						if (itemSheet != null && allowedCategories.Contains(itemSheet.Value.ItemUICategory.RowId)) continue;

						// Item is protected, skip it
						if (plan.ExcludeProtected && s.IMProtectList.Contains(item->ItemId)) continue;
						if (S.CabinetManager.ShouldExcludeItemFromProcessing(item->ItemId)) continue;

						// Check player inventory has space for this item
						numberToWithdraw = (int)Utils.GetAmountThatCanFit(Utils.PlayerInvetories, item->ItemId,
						    item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), out _);
					}

					if (numberToWithdraw == 0)
					{
						InternalLog.Debug($"[TWNI] Cannot fit {ExcelItemHelper.GetName(item->ItemId, true)} in player inventory, skipping.");
						continue;
					}

					// Check per-retainer withdrawal limit
					if (ItemsWithdrawnThisRetainer >= C.MaxWithdrawNonPlanItemsPerRetainer)
					{
						InternalLog.Debug($"[TWNI] Reached max withdraw limit ({C.MaxWithdrawNonPlanItemsPerRetainer}) for this retainer.");
						return true;
					}


					InternalLog.Debug($"[TWNI] Withdrawing from slot {i}/{type}: {ExcelItemHelper.GetName(item->ItemId, true)} x{item->Quantity} (canFit={numberToWithdraw})");

					ItemsWithdrawnThisRetainer++;
					TaskEntrustDuplicates.MoveSlotFromToRetainerInventoryUnsafe(
					    item, (int)Math.Min(item->Quantity, numberToWithdraw), i, type, Utils.RetainerInventories);
					return false;
				}
			}

			foreach (var kvp in shortfalls)
				InternalLog.Debug($"[TWNI] AmountToKeep unsatisfied: {ExcelItemHelper.GetName(kvp.Key, true)} shortfall={kvp.Value}");

			return true;
		}
		catch (Exception e)
		{
			e.Log();
		}
		return false;
	}

	static Dictionary<uint, int> ComputeShortfalls(EntrustPlan plan)
	{
		var shortfalls = new Dictionary<uint, int>();
		foreach (var entry in plan.EntrustItemsAmountToKeep)
		{
			var playerCount = Utils.GetItemCount(Utils.PlayerInvetories, entry.Key);
			var shortfall = entry.Value - playerCount;
			if (shortfall > 0)
			{
				shortfalls[entry.Key] = (int)shortfall;
				InternalLog.Debug($"[TWNI] AmountToKeep: {ExcelItemHelper.GetName(entry.Key, true)} player={playerCount} keep={entry.Value} shortfall={shortfall}");
			}
		}
		return shortfalls;
	}

}
