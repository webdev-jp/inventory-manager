using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.RemoteSupport;

public sealed record SplashtopDevice(int InventoryId, string DeviceName, string SerialNumber, string MacAddress);

public sealed class SplashtopDevices(string path)
{
    public static string NormalizeMac(string value)
    {
        if (!Regex.IsMatch(value.Trim(), @"^(?:[0-9a-fA-F]{12}|(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2})$"))
            throw new ArgumentException("Enter the computer's MAC address from Splashtop (12 hex digits, optionally separated by colons or hyphens).");
        var mac = value.Trim().Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (mac is "000000000000" or "FFFFFFFFFFFF") throw new ArgumentException("Enter a valid computer MAC address.");
        return mac;
    }

    public static string Account(string value)
    {
        var account = value.Trim();
        if (!MailAddress.TryCreate(account, out var email) || email.Address != account)
            throw new ArgumentException("Enter the email address you use to sign in to Splashtop.");
        return account;
    }

    public static Uri ConnectionUri(string account, string mac) => new(
        "st-business://com.splashtop.business?account=" + Uri.EscapeDataString(Account(account)) + "&mac=" + NormalizeMac(mac));

    private List<SplashtopDevice> Read()
    {
        if (!File.Exists(path)) return [];
        var records = JsonSerializer.Deserialize<List<SplashtopDevice>>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Splashtop device settings could not be read.");
        if (records.Any(r => r is null) || records.Select(r => r.InventoryId).Distinct().Count() != records.Count)
            throw new InvalidDataException("Splashtop device settings contain duplicate or empty entries.");
        return records;
    }

    public string? Find(InventoryItem device)
    {
        var entry = Read().SingleOrDefault(r => r.InventoryId == device.Id);
        return entry is not null && string.Equals(entry.DeviceName, device.DeviceName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.SerialNumber, device["SerialNumber"], StringComparison.OrdinalIgnoreCase)
            ? NormalizeMac(entry.MacAddress) : null;
    }

    public void Save(InventoryItem device, string mac)
    {
        if (InventorySchema.IsNoDevice(device.DeviceName)) throw new ArgumentException("Select a real computer.");
        var normalized = NormalizeMac(mac);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var gate = new InventoryLock(path + ".lock");
        var handle = gate.Acquire() ?? throw new IOException("Splashtop settings are busy. Try again.");
        try
        {
            var records = Read();
            records.RemoveAll(r => r.InventoryId == device.Id);
            records.Add(new(device.Id, device.DeviceName, device["SerialNumber"], normalized));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        finally { gate.Release(handle); }
    }
}
