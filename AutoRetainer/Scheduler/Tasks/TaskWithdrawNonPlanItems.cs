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
/// Withdraws all items from the retainer's inventory that do not match the assigned entrust plan.
/// Complements RecursivelyReverseEntrustItems (which withdraws items that *do* match the plan).
/// </summary>
internal static unsafe class TaskWithdrawNonPlanItems
{
	/// <summary>
	/// Running count of items withdrawn from the current retainer. Resets when moving to the next retainer.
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


		// Build allowedItems array to avoid having to re-compute it ever iteration of WithdrawNonPlanItems.
		HashSet<uint> allowedItems = AllowedItemsForPlan(plan);

		P.TaskManager.Enqueue((System.Action)(() =>
		{
			TaskEntrustDuplicates.WasOpen = false;
			ItemsWithdrawnThisRetainer = 0;
		}), "Reset state");
		P.TaskManager.Enqueue(() => TryGetAddonByName<AtkUnitBase>("SelectString", out var addon) && IsAddonReady(addon), "Wait SelectString ready");
		P.TaskManager.Enqueue(() => WithdrawNonPlanItems(plan, allowedItems), $"Withdraw non-plan items ({plan.Guid} | {plan.Name})", new(timeLimitMS: 60 * 60 * 1000));
		P.TaskManager.Enqueue(() => !TaskEntrustDuplicates.WasOpen || TaskVendorItems.CloseInventory() == true);
	}

	/// <summary>
	/// Main recursive loop. Builds a set of "allowed" item IDs from the entrust plan,
	/// then iterates the retainer inventory withdrawing any items not in that set.
	/// </summary>
	private static bool? WithdrawNonPlanItems(EntrustPlan plan, HashSet<uint> allowedItems)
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

			InternalLog.Debug($"[TWNI] Plan \"{plan.Name}\" allows {allowedItems.Count} item IDs.");

			// Phase 1: Withdraw plan items to satisfy "amount to keep" targets
			foreach (var entry in plan.EntrustItemsAmountToKeep)
			{
				var itemID = entry.Key;
				var toKeep = entry.Value;
				var playerCount = Utils.GetItemCount(Utils.PlayerInvetories, itemID);
				var shortfall = toKeep - playerCount;
				if (shortfall <= 0) continue;

				InternalLog.Debug($"[TWNI] AmountToKeep: {ExcelItemHelper.GetName(itemID, true)} player={playerCount} keep={toKeep} shortfall={shortfall}");

				foreach (var type in Utils.RetainerInventories)
				{
					if (shortfall <= 0) break;
					var inv = InventoryManager.Instance()->GetInventoryContainer(type);
					for (var i = 0; i < inv->Size; i++)
					{
						var item = inv->GetInventorySlot(i);
						if (item->ItemId != itemID) continue;

						var canFit = Utils.GetAmountThatCanFit(Utils.PlayerInvetories, item->ItemId,
						    item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), out _);
						if (canFit == 0)
						{
							InternalLog.Debug($"[TWNI] Inventory full during AmountToKeep withdrawal, stopping.");
							return true;
						}

						var toWithdraw = (int)Math.Min(Math.Min(item->Quantity, (int)shortfall), canFit);
						if (toWithdraw <= 0) continue;

						InternalLog.Debug($"[TWNI] Withdrawing from slot {i}/{type}: {ExcelItemHelper.GetName(item->ItemId, true)} x{toWithdraw} (AmountToKeep shortfall={shortfall})");

						ItemsWithdrawnThisRetainer++;
						TaskEntrustDuplicates.MoveSlotFromToRetainerInventoryUnsafe(
						    item, toWithdraw, i, type, Utils.RetainerInventories);
						return false;
					}
				}
			}

			// Phase 2: Withdraw items NOT in allowed set
			foreach (var type in Utils.RetainerInventories)
			{
				var inv = InventoryManager.Instance()->GetInventoryContainer(type);
				for (var i = 0; i < inv->Size; i++)
				{
					var item = inv->GetInventorySlot(i);
					if (item->ItemId == 0) continue;

					// Item matches plan, skip it
					if (allowedItems.Contains(item->ItemId)) continue;

					// Item is protected, skip it
					if (plan.ExcludeProtected && s.IMProtectList.Contains(item->ItemId)) continue;
					if (S.CabinetManager.ShouldExcludeItemFromProcessing(item->ItemId)) continue;

					// Check per-retainer withdrawal limit
					if (ItemsWithdrawnThisRetainer >= C.MaxWithdrawNonPlanItemsPerRetainer)
					{
						InternalLog.Debug($"[TWNI] Reached max withdraw limit ({C.MaxWithdrawNonPlanItemsPerRetainer}) for this retainer.");
						return true;
					}

					// Check player inventory has space for this item
					var canFit = Utils.GetAmountThatCanFit(Utils.PlayerInvetories, item->ItemId,
					    item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), out _);
					if (canFit == 0)
					{
						InternalLog.Debug($"[TWNI] Cannot fit {ExcelItemHelper.GetName(item->ItemId, true)} in player inventory, skipping.");
						continue;
					}

					InternalLog.Debug($"[TWNI] Withdrawing from slot {i}/{type}: {ExcelItemHelper.GetName(item->ItemId, true)} x{item->Quantity} (canFit={canFit})");

					// Reuse existing bidirectional move function
					ItemsWithdrawnThisRetainer++;
					TaskEntrustDuplicates.MoveSlotFromToRetainerInventoryUnsafe(
					    item, (int)Math.Min(item->Quantity, canFit), i, type, Utils.RetainerInventories);
					return false; // yield to process one item at a time
				}
			}

			return true; // done, no more items to withdraw
		}
		catch (Exception e)
		{
			e.Log();
		}
		return false;
	}

	static HashSet<uint> AllowedItemsForPlan(EntrustPlan plan) {
		HashSet<uint> allowedItems = [];

		// Add individual plan items
		foreach (var id in plan.EntrustItems)
		{
			allowedItems.Add(id);
		}

		// Add items matching plan categories by scanning retainer inventory
		foreach (var type in Utils.RetainerInventories)
		{
			var inv = InventoryManager.Instance()->GetInventoryContainer(type);
			for (var i = 0; i < inv->Size; i++)
			{
				var item = inv->GetInventorySlot(i);
				if (item->ItemId == 0) continue;
				var itemSheet = ExcelItemHelper.Get(item->ItemId);
				if (itemSheet == null) continue;
				if (plan.EntrustCategories.TryGetFirst(c => c.ID == itemSheet.Value.ItemUICategory.RowId, out _))
				{
					allowedItems.Add(item->ItemId);
				}
			}
		}

		return allowedItems;
	}
}
