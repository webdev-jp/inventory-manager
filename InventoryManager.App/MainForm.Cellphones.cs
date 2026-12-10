using InventoryManager.Core.CellPhones;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private readonly DataGridView _cellphoneGrid=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,
        AllowUserToDeleteRows=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,AutoGenerateColumns=false,
        RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect};
    private readonly TextBox _cellphoneSearch=new(){Width=300};
    private readonly Label _cellphoneCount=new(){AutoSize=true,Margin=new(15,7,3,3)};
    private TabPage BuildCellphonesTab()
    {
        var tab=new TabPage("Cellphones");
        foreach(var column in new[]{("FirstName","First Name"),("LastName","Last Name"),("Model","Phone Model"),("PhoneNumber","Phone Number")})
            _cellphoneGrid.Columns.Add(new DataGridViewTextBoxColumn{DataPropertyName=column.Item1,Name=column.Item1,HeaderText=column.Item2});
        var bar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=44,Padding=new(8)};
        bar.Controls.Add(new Label{Text="Search:",AutoSize=true,Margin=new(3,4,3,3)});
        bar.Controls.Add(_cellphoneSearch);bar.Controls.Add(_cellphoneCount);
        _cellphoneSearch.TextChanged+=(_,_)=>RefreshCellphones();
        tab.Controls.Add(_cellphoneGrid);tab.Controls.Add(bar);return tab;
    }
    private void RefreshCellphones()
    {
        var all=CellphoneView.Build(_store.Items,_adPeople);
        var term=_cellphoneSearch.Text.Trim();
        var rows=all.Where(p=>term.Length==0||$"{p.FirstName} {p.LastName} {p.Model} {p.PhoneNumber}".Contains(term,StringComparison.OrdinalIgnoreCase)).ToList();
        _cellphoneGrid.DataSource=rows;
        _cellphoneCount.Text=$"{rows.Count} of {all.Count} cellphone(s)";
    }
}
