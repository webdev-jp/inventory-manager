using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.CellPhones;

public sealed record CellphoneRow(string FirstName,string LastName,string Model,string PhoneNumber);

public static class CellphoneView
{
    public static IReadOnlyList<CellphoneRow> Build(IEnumerable<InventoryItem> items,IReadOnlyList<AdPersonInfo>? adPeople=null)
    {
        var phones=PeopleView.Build(items.ToList(),adPeople).Where(PeopleView.IsVisiblePerson)
            .SelectMany(person=>person.Records.Where(r=>!string.IsNullOrWhiteSpace(r["CellPhone"])||!string.IsNullOrWhiteSpace(r["DeviceModel"]))
                .Select(r=>new{Owner=person.Username.Length>0?person.Username:person.FirstName+"|"+person.LastName,
                    person.FirstName,person.LastName,Number=r["CellPhone"].Trim(),Model=r["DeviceModel"].Trim()}));
        return phones.GroupBy(p=>(p.Owner.ToUpperInvariant(),
                p.Number.Length>0?string.Concat(p.Number.Where(char.IsDigit)):"model:"+p.Model.ToUpperInvariant()))
            .Select(g=>new CellphoneRow(g.First().FirstName,g.First().LastName,
                string.Join(" / ",g.Select(p=>p.Model).Where(m=>m.Length>0).Distinct(StringComparer.OrdinalIgnoreCase)),g.First().Number))
            .OrderBy(p=>p.LastName).ThenBy(p=>p.FirstName).ThenBy(p=>p.PhoneNumber).ToArray();
    }
}
