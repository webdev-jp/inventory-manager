using System.Text.Json;
using System.Text.Json.Nodes;
using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Persistence;

/// <summary>
/// Direct port of the PowerShell build's Load-Inventory / Save-Inventory / Read-InventoryFileRaw
/// / Get-InventorySnapshotMap / ConvertTo-InventoryRowObject. Multi-user-safe save: merges only
/// THIS instance's own added/changed/deleted items (found by diffing the in-memory list against
/// the snapshot taken at its last Load/Save) onto whatever is CURRENTLY on disk, under a
/// cross-machine lock - never a blind full-file overwrite. That means two people saving different
/// items around the same time both keep their changes, instead of whoever saves last silently
/// erasing the other's edit.
///
/// JSON shape is intentionally identical to the PowerShell build's inventory.json (same property
/// names/casing, same special-column set, same per-item flat object) so a copy of a real
/// inventory.json can be loaded here directly during the rewrite's parity period.
/// </summary>
public sealed class InventoryStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public string DataFilePath { get; }

    private readonly InventoryLock _lock;
    private Dictionary<int, string> _lastSyncSnapshot = new();
    private Dictionary<int, InventoryItem> _lastLoadedItems = new();

    public List<InventoryItem> Items { get; private set; } = [];

    /// <summary>Field-level changes detected by the most recent Save() call, for items that
    /// already existed (never populated for a brand-new item - that's a creation, not a
    /// "modification"). Feeds the per-field audit trail (local tamper-evident log + AD Notes
    /// mirror) - see MainForm.RecordFieldChangeAudits.</summary>
    public IReadOnlyList<InventoryFieldChange> LastSaveFieldChanges { get; private set; } = [];
    public IReadOnlyList<string> LastSaveCreatedDevices { get; private set; } = [];
    public IReadOnlyList<string> LastSaveDeletedDevices { get; private set; } = [];

    /// <summary>New rows the most recent Save() had to give a different Id (old Id -> new Id)
    /// because another session had already saved a row under that Id. The InventoryItem objects
    /// the caller holds were updated in place, so code that keeps a reference sees the final Id.</summary>
    public IReadOnlyDictionary<int, int> LastSaveRenumberedIds { get; private set; } = new Dictionary<int, int>();

    public InventoryStore(string dataFilePath, InventoryLock? inventoryLock = null)
    {
        DataFilePath = dataFilePath;
        _lock = inventoryLock ?? new InventoryLock(dataFilePath + ".lock");
    }

    public bool ApplyLoadedSnapshot(InventoryStore snapshot)
    {
        var current = BuildSnapshotMap(Items, includeEditLocks: false);
        var incoming = BuildSnapshotMap(snapshot.Items, includeEditLocks: false);
        var changed = current.Count != incoming.Count
            || incoming.Any(row => !current.TryGetValue(row.Key, out var value) || value != row.Value);
        Items = snapshot.Items;
        _lastSyncSnapshot = snapshot._lastSyncSnapshot;
        _lastLoadedItems = snapshot._lastLoadedItems;
        return changed;
    }

    public void Load()
    {
        var items = new List<InventoryItem>();
        foreach (var obj in ReadRawFromDisk())
        {
            items.Add(FromJsonObject(obj));
        }

        // Baselines must be captured from on-disk truth BEFORE MigrateRemovedStatuses mutates
        // anything below - otherwise a migrated row's new Status would match its own baseline and
        // Save()'s diff would never notice it needs writing back to disk.
        _lastSyncSnapshot = BuildSnapshotMap(items);
        // Full per-field baseline (a deep clone, not just the cheap joined-string snapshot above)
        // so the next Save() can report exactly WHICH field changed and what it changed from/to,
        // not just "this item's combined state differs."
        _lastLoadedItems = items.ToDictionary(i => i.Id, i => i.Clone());

        var migratedAny = MigrateRemovedStatuses(items);
        Items = items;

        if (migratedAny)
        {
            // A real state transition, not a transient in-memory patch - persist it immediately so
            // every other admin's session (and the raw JSON file itself) converges on the new
            // status the next time anyone loads or saves, rather than re-discovering the same
            // stale rows on every future Load() forever. Goes through the normal Core-only Save()
            // path - no AD write, no App-layer audit mirror (see RecordFieldChangeAudits in
            // MainForm) - this is a schema upgrade, not a user-driven edit.
            Save();
        }
    }

    /// <summary>One-time upgrade for rows still carrying a Status this schema no longer defines.
    /// Maintainer removed the Terminated/Unknown/User Not in AD tabs 2026-09-23 ("remove anything and
    /// everything that attaches itself to those tabs") and asked specifically that a terminated
    /// device land in Disabled Devices with its AD Notes updated (now handled at offboarding time by
    /// MainForm.OnOffboardingToolClosed - see there for the new-offboard path). This is the
    /// complementary one-time fix for rows that were ALREADY in one of the three removed statuses
    /// before this schema change shipped, on any admin's machine, at whatever moment their app
    /// happens to load the shared file next: Terminated folds into Disabled Devices (same
    /// destination the live offboarding flow now uses); Unknown and User Not in AD both fold into
    /// Device Inventory (their most likely true resting tab - AD Sync/Check AD will simply
    /// re-flag/re-classify them on the next run same as any other Current row, and a User Not in
    /// AD row's ADFlagReason is untouched by this method, so its red highlight survives the move
    /// unchanged). Computer Not in AD (removed 2026-10-19) folds into Device Inventory the same
    /// way, keeping its ADComputerNotFound flag (purple highlight). Idempotent - a row already on
    /// a still-valid status is left alone, so this is a
    /// no-op on every load after the first one that actually finds something to migrate.</summary>
    private static bool MigrateRemovedStatuses(List<InventoryItem> items)
    {
        var migrated = false;
        foreach (var item in items)
        {
            var newStatus = item.Status switch
            {
                "Terminated" => "DisabledDevices",
                "Unknown" => "Current",
                "NotInAD" => "Current",
                // Removed 2026-10-19. A device with no AD computer object is now only FLAGGED
                // (ADComputerNotFound -> purple row, still reported by AD Sync), never filed on its
                // own tab. The flag is untouched here, so the purple highlight survives the move.
                "ComputerNotInAD" => "Current",
                _ => null,
            };
            if (newStatus is not null)
            {
                item.Status = newStatus;
                migrated = true;
            }
        }
        return migrated;
    }

    public InventorySaveResult Save() => SaveCore(null);

    public InventorySaveResult SaveRecordEdit(int id, string actor, string lease) =>
        SaveCore((id, actor, lease));

    private InventorySaveResult SaveCore((int Id, string Actor, string Lease)? recordEdit)
    {
        // Routine details are audited without requiring a helpdesk ticket. Assignment/status
        // changes and record creation/deletion retain the ticket requirement.
        if(Items.Any(i=>!_lastLoadedItems.TryGetValue(i.Id,out var prior)
                ||i.Status!=prior.Status||new[]{"FirstName","LastName","Username","DeviceUse"}.Any(key=>i[key]!=prior[key]))
            ||_lastLoadedItems.Keys.Except(Items.Select(i=>i.Id)).Any())InventoryManager.Core.Tickets.TicketRequirement.Require();
        var lockHandle = _lock.Acquire();
        if (lockHandle is null)
        {
            return InventorySaveResult.LockTimedOut;
        }
        try
        {
            var localSnapshot = BuildSnapshotMap(Items);
            var priorSnapshot = _lastSyncSnapshot;

            var changedIds = localSnapshot.Keys
                .Where(id => !priorSnapshot.TryGetValue(id, out var prior) || prior != localSnapshot[id])
                .ToList();
            var deletedIds = priorSnapshot.Keys
                .Where(id => !localSnapshot.ContainsKey(id))
                .ToList();

            LastSaveFieldChanges = ComputeFieldChanges(changedIds);
            var createdDevices=Items.Where(i=>!priorSnapshot.ContainsKey(i.Id)).Select(i=>i.DeviceName).ToArray();
            var deletedDevices=deletedIds.Where(id=>_lastLoadedItems.ContainsKey(id)).Select(id=>_lastLoadedItems[id].DeviceName).ToArray();

            var diskMap = new Dictionary<int, JsonObject>();
            // Rows whose Id isn't a usable integer (a corrupt or maliciously hand-edited
            // inventory.json - e.g. "Id":"=cmd|'/c calc'!A1", a bool, or an out-of-range number)
            // are never coerced to int here. The previous GetId did obj.GetValue<int>(), which
            // THREW on any such value and crashed the whole save/load for every session sharing
            // the file. They're now carried through verbatim so a single poisoned row can neither
            // crash the app nor silently drop legitimate data.
            var passthrough = new List<JsonObject>();
            foreach (var obj in ReadRawFromDisk())
            {
                if (TryGetId(obj, out var id))
                {
                    diskMap[id] = obj;
                }
                else
                {
                    passthrough.Add(obj);
                }
            }

            if (recordEdit is { } edit &&
                (!diskMap.TryGetValue(edit.Id, out var editedRow) ||
                 !MatchesEditLease(FromJsonObject(editedRow), edit.Actor, edit.Lease)))
                throw new InvalidOperationException("The record changed or was checked out by another session. Reopen it before saving.");

            // New rows get their Id from InventorySchema.GetNextId (highest Id in THIS session's
            // memory + 1). Two sessions adding at about the same time pick the same Id, and the
            // second save used to overwrite the first session's new row on disk without a word.
            // A row that is new to this session (not in its last-loaded snapshot) but whose Id is
            // already taken on disk belongs to someone else - give ours the next free Id instead,
            // decided here inside the cross-machine lock so two savers can't both pick it.
            var renumbered = new Dictionary<int, int>();
            var nextFreeId = Math.Max(
                diskMap.Count == 0 ? 0 : diskMap.Keys.Max(),
                Items.Count == 0 ? 0 : Items.Max(i => i.Id)) + 1;
            foreach (var id in changedIds)
            {
                var localItem = Items.FirstOrDefault(i => i.Id == id);
                // An item this session both added AND then deleted again before ever saving
                // won't be found - nothing to merge in, which is correct.
                if (localItem is null)
                {
                    continue;
                }
                var targetId = id;
                if (priorSnapshot.ContainsKey(id) && diskMap.TryGetValue(id, out var protectedRow))
                    InventoryManager.Core.Transfer.LoanerAssignment.Protect(FromJsonObject(protectedRow), localItem);
                if (!priorSnapshot.ContainsKey(id) && diskMap.ContainsKey(id))
                {
                    targetId = nextFreeId++;
                    localItem.Id = targetId;
                    renumbered[id] = targetId;
                }
                // Preserve parked metadata without exposing the redesigned workflows.
                if (diskMap.TryGetValue(targetId, out var existingRaw) && existingRaw["AssetDetails"] is { } metadata)
                    localItem["AssetDetails"] = metadata.GetValue<string>();
                diskMap[targetId] = ToJsonObject(localItem);
            }
            LastSaveRenumberedIds = renumbered;
            foreach (var id in deletedIds)
            {
                // If someone else's concurrent edit to this same item is sitting on disk and this
                // session deleted it locally, the deletion wins - safer than silently
                // resurrecting an item someone intentionally removed.
                if (diskMap.TryGetValue(id, out var protectedRow))
                    InventoryManager.Core.Transfer.LoanerAssignment.Protect(FromJsonObject(protectedRow), null);
                diskMap.Remove(id);
            }

            var merged = new JsonArray(diskMap
                .OrderBy(kv => kv.Key)
                .Select(kv => (JsonNode)kv.Value.DeepClone())
                .Concat(passthrough.Select(o => (JsonNode)o.DeepClone()))
                .ToArray());

            var tempPath = DataFilePath + ".tmp";
            File.WriteAllText(tempPath, merged.ToJsonString(WriteOptions));
            // Write-then-move, not a direct write to DataFilePath - a reader (another session's
            // Load, or this one's own periodic refresh) can never see a half-written file.
            File.Move(tempPath, DataFilePath, overwrite: true);
            LastSaveCreatedDevices=createdDevices;LastSaveDeletedDevices=deletedDevices;
        }
        finally
        {
            _lock.Release(lockHandle);
        }

        // Reload from the merged, now-canonical file - this also picks up anything OTHER
        // sessions added/changed since this instance's own last load, not just what this save
        // just wrote.
        Load();
        return InventorySaveResult.Success;
    }

    /// <summary>
    /// Port of Show-RestoreBackupDialog's restore step: a real, intentional full-file replacement
    /// (unlike Save's per-row merge), still under the same cross-machine lock so it can't land in
    /// the middle of another session's own save. Caller is responsible for backing up the current
    /// content first (see BackupManager.RunPeriodicCheck) - this method only performs the swap.
    /// </summary>
    public void AssignLoaner(int originalId, int loanerId, string username, string actor, string ticket) =>
        ChangeInventoryRows(items => InventoryManager.Core.Transfer.LoanerAssignment.Assign(items, originalId, loanerId, username, actor, ticket));

    public void ReturnLoaner(int deviceId, string sessionId, string actor) =>
        ChangeInventoryRows(items => InventoryManager.Core.Transfer.LoanerAssignment.Return(items, deviceId, sessionId, actor));

    public void CancelLoaner(IReadOnlyList<InventoryItem> expected,string sessionId,string username,string actor,string ticket,string reason)=>
        ChangeInventoryRows(items=>InventoryManager.Core.Transfer.LoanerAssignment.Cancel(items,expected,sessionId,username,actor,ticket,reason),includeNewRows:true);

    public void LinkRecordTicket(int id,string expectedDevice,string expectedUsername,string? expectedSession,string ticket,string actor) =>
        ChangeInventoryRows(items=>InventoryManager.Core.Transfer.LoanerAssignment.LinkTicket(items,id,expectedDevice,expectedUsername,expectedSession,ticket,actor));

    public string ReserveLoaner(int originalId, int loanerId, string username, string actor, string ticket)
    {
        var claim=actor+"/loaner/"+Guid.NewGuid().ToString("N");
        ChangeInventoryRows(items =>
        {
            InventoryManager.Core.Transfer.LoanerAssignment.Assign(items.Select(i=>i.Clone()).ToList(),originalId,loanerId,username,actor,ticket,true);
            foreach(var id in new[]{originalId,loanerId}) RecordEditLock.Acquire(items.Single(i=>i.Id==id),claim,DateTime.UtcNow);
            return new[]{originalId,loanerId};
        });
        return claim;
    }
    public void CommitReservedLoaner(int originalId,int loanerId,string username,string actor,string ticket,string claim,
        string? repairProblem=null,string? plannedRepairs=null,DateTimeOffset? assignedAt=null)
    {
        if(!claim.StartsWith(actor+"/loaner/",StringComparison.Ordinal))throw new InvalidOperationException("Loaner reservation belongs to a different operator.");
        ChangeInventoryRows(items=>
        {
            foreach(var id in new[]{originalId,loanerId})
            {
                var row=items.Single(i=>i.Id==id);
                if(string.IsNullOrWhiteSpace(claim)||row.EditLockedBy!=claim)throw new InvalidOperationException("Loaner reservation changed; review the device's AD enabled state before retrying.");
                RecordEditLock.Release(row,claim);
            }
            var changed = InventoryManager.Core.Transfer.LoanerAssignment.Assign(items,originalId,loanerId,username,actor,ticket,true,assignedAt);
            if (repairProblem is not null || plannedRepairs is not null)
            {
                var original = items.Single(i => i.Id == originalId);
                var session = InventoryManager.Core.Transfer.LoanerAssignment.Get(original)!.SessionId;
                InventoryManager.Core.Transfer.DeviceRepairs.Open(original, session, ticket, repairProblem ?? "", plannedRepairs ?? "", actor);
            }
            return changed;
        });
    }
    public void ReleaseLoanerReservation(string claim)
    {
        if(string.IsNullOrWhiteSpace(claim))return;
        ChangeInventoryRows(items=>
        {
            var rows=items.Where(i=>i.EditLockedBy==claim).ToList();
            foreach(var row in rows)RecordEditLock.Release(row,claim);
            return rows.Select(i=>i.Id).ToList();
        },requireTicket:false);
    }

    public void StartDeviceRepair(InventoryItem expected,string ticket,string problem,string planned,string actor)=>
        ChangeInventoryRows(items=>InventoryManager.Core.Transfer.DeviceRepairs.StartStandalone(items,expected,ticket,problem,planned,actor));
    public void FinishDeviceRepair(InventoryItem expected,string orderId,string actor,string note,bool sendTicketUpdate=true,string closureFieldsJson="")=>
        ChangeInventoryRows(items=>InventoryManager.Core.Transfer.DeviceRepairs.FinishStandalone(items,expected,orderId,actor,note,sendTicketUpdate,closureFieldsJson),requireTicket:false);
    public void LinkDeviceRepairTicket(InventoryItem expected,string orderId,string ticket,string actor)=>
        ChangeInventoryRows(items=>InventoryManager.Core.Transfer.DeviceRepairs.LinkStandaloneTicket(items,expected,orderId,ticket,actor),requireTicket:false);
    public void UpdateRepairOrder(InventoryItem expected, string? orderId, string ticket, string problem,
        string plannedRepairs, string note, string actor, string entryId) =>
        ChangeInventoryRows(items => InventoryManager.Core.Transfer.DeviceRepairs.Update(items, expected, orderId,
            ticket, problem, plannedRepairs, note, actor, entryId));

    public string ReserveLoanerReturn(int deviceId, string sessionId, string actor)
    {
        var claim = actor + "/loaner/" + Guid.NewGuid().ToString("N");
        ChangeInventoryRows(items =>
        {
            var ids = InventoryManager.Core.Transfer.LoanerAssignment.Return(items.Select(i => i.Clone()).ToList(), deviceId, sessionId, actor);
            foreach (var id in ids) RecordEditLock.Acquire(items.Single(i => i.Id == id), claim, DateTime.UtcNow);
            return ids;
        });
        return claim;
    }

    public void CommitReservedLoanerReturn(int deviceId, string sessionId, string actor, string claim)
    {
        if (!claim.StartsWith(actor + "/loaner/", StringComparison.Ordinal)) throw new InvalidOperationException("Loaner return reservation belongs to another operator.");
        ChangeInventoryRows(items =>
        {
            var link = InventoryManager.Core.Transfer.LoanerAssignment.Get(items.Single(i => i.Id == deviceId))
                ?? throw new InvalidOperationException("The loaner link changed before return confirmation.");
            if (link.SessionId != sessionId) throw new InvalidOperationException("The loaner session changed before return confirmation.");
            foreach (var id in new[] { link.OriginalId, link.LoanerId })
            {
                var row = items.Single(i => i.Id == id);
                if (string.IsNullOrWhiteSpace(claim) || row.EditLockedBy != claim) throw new InvalidOperationException("The loaner return reservation changed. AD may already have disabled the loaner; review before retrying.");
                RecordEditLock.Release(row, claim);
            }
            return InventoryManager.Core.Transfer.LoanerAssignment.Return(items, deviceId, sessionId, actor);
        });
    }

    public string ReserveDeviceTransfer(InventoryItem expected,string actor,string username)
    {
        var claim=actor+"/device-transfer/"+Guid.NewGuid().ToString("N");
        ChangeInventoryRows(items=>{
            InventoryManager.Core.Transfer.DeviceTransfer.Validate(items,expected,actor,username);
            RecordEditLock.Acquire(items.Single(i=>i.Id==expected.Id),claim,DateTime.UtcNow);
            return new[]{expected.Id};
        });
        return claim;
    }
    public void CommitDeviceTransfer(InventoryItem expected,InventoryManager.Core.Ad.AdUserInfo person,string actor,string ticket,string claim)
    {
        if(!claim.StartsWith(actor+"/device-transfer/",StringComparison.Ordinal))throw new InvalidOperationException("Device transfer belongs to another operator.");
        ChangeInventoryRows(items=>{
            var row=items.Single(i=>i.Id==expected.Id);
            if(row.EditLockedBy!=claim)throw new InvalidOperationException("The device reservation changed. AD description may already have changed; review before retrying.");
            RecordEditLock.Release(row,claim);
            return InventoryManager.Core.Transfer.DeviceTransfer.Apply(items,expected,person,actor,ticket);
        },true);
    }
    public string ReserveDisabledDeviceRestore(InventoryItem expected, string actor)
    {
        var claim = actor + "/device-restore/" + Guid.NewGuid().ToString("N");
        ChangeInventoryRows(items =>
        {
            var row = FindDisabledDeviceForRestore(items, expected);
            if (RecordEditLock.IsLockedByOther(row, claim, DateTime.UtcNow))
                throw new InvalidOperationException("The device is open in another operation. Close it or retry shortly.");
            RecordEditLock.Acquire(row, claim, DateTime.UtcNow);
            return [row.Id];
        });
        return claim;
    }

    public void CommitDisabledDeviceRestore(InventoryItem expected, string actor, string claim)
    {
        if (!claim.StartsWith(actor + "/device-restore/", StringComparison.Ordinal))
            throw new InvalidOperationException("The restore reservation belongs to another operator.");
        ChangeInventoryRows(items =>
        {
            var row = FindDisabledDeviceForRestore(items, expected);
            if (row.EditLockedBy != claim)
                throw new InvalidOperationException("The restore reservation changed. Review the device in AD before retrying.");
            row.Status = "Current";
            row.ADComputerDisabled = "";
            row.ADComputerNotFound = "";
            RecordEditLock.Release(row, claim);
            return [row.Id];
        });
    }

    private static InventoryItem FindDisabledDeviceForRestore(List<InventoryItem> items, InventoryItem expected)
    {
        var row = items.SingleOrDefault(i => i.Id == expected.Id);
        if (row is null || row.Status != "DisabledDevices" || row.DeviceName != expected.DeviceName
            || row["SerialNumber"] != expected["SerialNumber"] || row["Domain"] != expected["Domain"]
            || row.Username != expected.Username || row["DeviceUse"] != expected["DeviceUse"])
            throw new InvalidOperationException("The disabled device changed. Refresh the inventory and try again.");
        if (InventorySchema.IsNoDevice(row.DeviceName) || row["Domain"] == "Off-Domain" || LoanerAssignment.Get(row) is not null)
            throw new InvalidOperationException("Select a domain-joined device without an active loaner arrangement.");
        return row;
    }

    public string? AcquireRecordEdit(int id, string actor)
    {
        string? error = null;
        ChangeInventoryRows(items =>
        {
            var row = items.FirstOrDefault(item => item.Id == id);
            if (row is null) error = "This record no longer exists.";
            else if (LoanerAssignment.Get(row) is not null)
                error = "This device is part of an active loaner assignment. Use Return Loaner / Restore Original first.";
            else if (RecordEditLock.IsLockedByOther(row, actor, DateTime.UtcNow))
                error = $"'{row.DeviceName}' is being edited by '{row.EditLockedBy}'. Record locks expire after 30 seconds.";
            if (error is not null || row is null) return [];
            RecordEditLock.Acquire(row, actor, DateTime.UtcNow);
            return [id];
        }, requireTicket: false);
        return error;
    }

    public void ReleaseRecordEdit(int id, string actor, string lease) =>
        ChangeInventoryRows(items =>
        {
            var row = items.FirstOrDefault(item => item.Id == id);
            if (row is null || !MatchesEditLease(row, actor, lease)) return [];
            RecordEditLock.Release(row, actor);
            return [id];
        }, requireTicket: false);

    private static bool MatchesEditLease(InventoryItem row, string actor, string lease) =>
        string.Equals(row.EditLockedBy, actor, StringComparison.OrdinalIgnoreCase) && row.EditLockedAtUtc == lease;

    private void ChangeInventoryRows(Func<List<InventoryItem>, IReadOnlyList<int>> change,bool includeNewRows=false,bool requireTicket=true)
    {
        if(requireTicket)InventoryManager.Core.Tickets.TicketRequirement.Require();
        var handle = _lock.Acquire() ?? throw new IOException("The shared inventory is busy. Try again.");
        try
        {
            var raw = ReadRawFromDisk();
            var working = raw.Select(FromJsonObject).ToList();
            var changed = change(working).ToHashSet();
            if(changed.Count==0)return;
            var replacements = working.Where(i => changed.Contains(i.Id)).ToDictionary(i => i.Id);
            var rows = raw.Select(row => TryGetId(row, out var id) && replacements.TryGetValue(id, out var item)
                ? ToJsonObject(item) : (JsonObject)row.DeepClone()).ToList();
            if(includeNewRows)
            {
                var existingIds=raw.Select(row=>TryGetId(row,out var id)?id:-1).ToHashSet();
                rows.AddRange(working.Where(i=>changed.Contains(i.Id)&&!existingIds.Contains(i.Id)).Select(ToJsonObject));
            }
            var merged = new JsonArray(rows.Select(r => (JsonNode)r).ToArray());
            File.WriteAllText(DataFilePath + ".tmp", merged.ToJsonString(WriteOptions));
            File.Move(DataFilePath + ".tmp", DataFilePath, overwrite: true);
        }
        finally { _lock.Release(handle); }
        Load();
    }

    public InventorySaveResult RestoreFromContent(string content)
    {
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        var lockHandle = _lock.Acquire();
        if (lockHandle is null)
        {
            return InventorySaveResult.LockTimedOut;
        }
        try
        {
            File.WriteAllText(DataFilePath, content);
        }
        finally
        {
            _lock.Release(lockHandle);
        }
        Load();
        return InventorySaveResult.Success;
    }

    private List<JsonObject> ReadRawFromDisk()
    {
        if (!File.Exists(DataFilePath))
        {
            return [];
        }
        var json = File.ReadAllText(DataFilePath);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        var node = JsonNode.Parse(json);
        return node switch
        {
            JsonArray array => array.OfType<JsonObject>().ToList(),
            JsonObject single => [single],
            _ => [],
        };
    }

    /// <summary>Reads a usable integer Id from a raw JSON object without ever throwing on bad
    /// input: accepts a JSON number or a numeric string, and reports failure (rather than
    /// crashing) for anything else, so one malformed row can't take down load/save.</summary>
    private static bool TryGetId(JsonObject obj, out int id)
    {
        id = 0;
        if (obj.TryGetPropertyValue("Id", out var node) && node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var asInt))
            {
                id = asInt;
                return true;
            }
            if (value.TryGetValue<string>(out var asString) && int.TryParse(asString, out var parsed))
            {
                id = parsed;
                return true;
            }
        }
        return false;
    }

    private static JsonObject ToJsonObject(InventoryItem item)
    {
        var obj = new JsonObject
        {
            ["Id"] = item.Id,
            ["Status"] = item.Status,
            ["ADFlagReason"] = item.ADFlagReason,
            ["ADComputerDisabled"] = item.ADComputerDisabled,
            ["ADComputerNotFound"] = item.ADComputerNotFound,
            ["IgnoreHighlight"] = item.IgnoreHighlight,
            ["IgnoreAdSync"] = item.IgnoreAdSync,
            ["EditLockedBy"] = item.EditLockedBy,
            ["EditLockedAtUtc"] = item.EditLockedAtUtc,
        };
        foreach (var field in InventorySchema.FieldDefs)
        {
            obj[field.Key] = item[field.Key];
        }
        return obj;
    }

    private static InventoryItem FromJsonObject(JsonObject obj)
    {
        string GetString(string key, string fallback = "")
        {
            if (obj.TryGetPropertyValue(key, out var node) && node is not null)
            {
                return node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToString();
            }
            return fallback;
        }

        var item = new InventoryItem
        {
            Id = TryGetId(obj, out var parsedId) ? parsedId : 0,
            Status = string.IsNullOrWhiteSpace(GetString("Status")) ? "Current" : GetString("Status"),
            ADFlagReason = GetString("ADFlagReason"),
            ADComputerDisabled = GetString("ADComputerDisabled"),
            ADComputerNotFound = GetString("ADComputerNotFound"),
            IgnoreHighlight = GetString("IgnoreHighlight"),
            IgnoreAdSync = GetString("IgnoreAdSync"),
            EditLockedBy = GetString("EditLockedBy"),
            EditLockedAtUtc = GetString("EditLockedAtUtc"),
        };
        foreach (var field in InventorySchema.FieldDefs)
        {
            item[field.Key] = GetString(field.Key);
        }
        return item;
    }

    /// <summary>
    /// Field-by-field diff between each changed item's CURRENT values and its value at the last
    /// Load()/Save() (<see cref="_lastLoadedItems"/>) - the actual per-field audit detail, as
    /// opposed to BuildSnapshotMap's cheap "did anything change at all" joined string. Only ever
    /// diffs <see cref="InventorySchema.FieldDefs"/> (the real, user-editable inventory fields)
    /// plus Status (a Move) - deliberately excludes EditLockedBy/EditLockedAtUtc (the per-record
    /// edit lock's own bookkeeping, not user data - logging every lock acquire/release as a "field
    /// change" would swamp the audit trail with noise) and the AD-Sync-owned flags
    /// (ADFlagReason/ADComputerDisabled/ADComputerNotFound/IgnoreHighlight/IgnoreAdSync), which are
    /// set by an automated check (or, for IgnoreAdSync, an explicit but separate toggle action -
    /// still not a "field edit" in the audit-trail sense) rather than a deliberate field edit. A
    /// brand-new item (not present in
    /// <see cref="_lastLoadedItems"/>) is a creation, not a modification, so it's skipped entirely.
    /// </summary>
    private List<InventoryFieldChange> ComputeFieldChanges(IEnumerable<int> changedIds)
    {
        var changes = new List<InventoryFieldChange>();
        foreach (var id in changedIds)
        {
            var current = Items.FirstOrDefault(i => i.Id == id);
            if (current is null || !_lastLoadedItems.TryGetValue(id, out var prior))
            {
                continue;
            }
            // Prefer the CURRENT Username, but fall back to the prior one when this very save is
            // what just cleared it (e.g. Offboarding's own inventory sync wipes Username in the
            // same save that also flips Status to DisabledDevices) - otherwise every change in that
            // save would be attributed to a blank identity and MainForm's AD-Notes mirror would
            // silently skip writing to the account the change is actually about. A real save where
            // the device genuinely never had a linked user still falls through to "" here, same as
            // before.
            var attributedUsername = !string.IsNullOrWhiteSpace(current.Username) ? current.Username : prior.Username;
            foreach (var field in InventorySchema.FieldDefs)
            {
                if (field.Key == "AssetDetails") continue;
                var oldValue = prior[field.Key];
                var newValue = current[field.Key];
                if (oldValue != newValue)
                {
                    changes.Add(new InventoryFieldChange(id, current.DeviceName, attributedUsername, field.Key, field.Label, oldValue, newValue));
                }
            }
            if (prior.Status != current.Status)
            {
                changes.Add(new InventoryFieldChange(id, current.DeviceName, attributedUsername, "Status", "Status", prior.Status, current.Status));
            }
        }
        return changes;
    }

    /// <summary>
    /// A cheap Id -> "all field values joined" map of the current in-memory items, used to
    /// detect exactly which items THIS instance added/changed/deleted since its last Load/Save -
    /// by diffing two snapshots at save time, never by tracking edits as they happen.
    /// </summary>
    private static Dictionary<int, string> BuildSnapshotMap(IEnumerable<InventoryItem> items, bool includeEditLocks = true)
    {
        const char unitSeparator = '';
        var map = new Dictionary<int, string>();
        foreach (var item in items)
        {
            var parts = new List<string>
            {
                item.Status, item.ADFlagReason, item.ADComputerDisabled, item.ADComputerNotFound, item.IgnoreHighlight,
                item.IgnoreAdSync,
            };
            if (includeEditLocks) parts.AddRange([item.EditLockedBy, item.EditLockedAtUtc]);
            parts.AddRange(InventorySchema.FieldDefs.Select(f => item[f.Key]));
            map[item.Id] = string.Join(unitSeparator, parts);
        }
        return map;
    }
}
