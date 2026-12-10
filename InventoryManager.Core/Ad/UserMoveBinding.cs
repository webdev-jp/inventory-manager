namespace InventoryManager.Core.Ad;

/// <summary>ADSI MoveHere/MoveTo requires a DN-bound source, even when the object was located by GUID.</summary>
public sealed record UserMoveBinding(string SourcePath,string RelativeName)
{
    public static UserMoveBinding From(UserNameSnapshot identity)
    {
        if(Uri.CheckHostName(identity.Server)!=UriHostNameType.Dns)throw new InvalidOperationException("A verified directory server is required.");
        var dn=identity.DistinguishedName;
        var parent=DistinguishedNameHelper.GetParentOuDn(dn);
        if(string.IsNullOrWhiteSpace(dn)||parent==dn||parent.Length==0)throw new InvalidOperationException("The verified AD account has no usable distinguished name.");
        var rdn=dn[..(dn.Length-parent.Length-1)];
        return new($"LDAP://{identity.Server}/{dn.Replace("/","\\/")}",rdn);
    }
}
