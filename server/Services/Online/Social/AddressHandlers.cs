using System.Text;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Social;

/// <summary>
/// GetAvatarAddress / UploadAvatarAddress (CN prize-address UI, no static caller on this build): the stored
/// AvatarAddressInfo{1 name, 2 phone, 3 address} is echoed with isSuccess = true. Expected; to be confirmed on a device.
/// </summary>
public sealed class AddressHandlers : ICommonHandler
{
    public const int MaxBytes = 256;

    public IEnumerable<string> Kinds => ["GetAvatarAddressRequest", "UploadAvatarAddressRequest"];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        if (kind == "UploadAvatarAddressRequest")
        {
            string name = "", phone = "", address = "";
            try
            {
                var info = CommonCodec.ReadFields(body).FirstOrDefault(f => f.Field == 1 && f.Wire == 2).Bytes ?? [];
                foreach (var f in CommonCodec.ReadFields(info).Where(f => f.Wire == 2))
                {
                    string v = KbeMsg.ClampUtf8(Encoding.UTF8.GetString(f.Bytes), MaxBytes);
                    if (f.Field == 1) name = v; else if (f.Field == 2) phone = v; else if (f.Field == 3) address = v;
                }
            }
            catch (FormatException) { return Benefit.Grants.Refuse(kind, "malformed address"); }
            ctx.Mutate(a => { var s = a.Online.Social; s.AddressName = name; s.AddressPhone = phone; s.Address = address; return true; });
            return new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), "address stored");
        }
        var acc = ctx.Account;
        var w = CommonCodec.Ok();
        if (acc != null)
        {
            var s = acc.Online.Social;
            var i = new ProtoWriter();
            i.OptString(1, s.AddressName);
            i.OptString(2, s.AddressPhone);
            i.OptString(3, s.Address);
            w.LenField(2, i.ToArray());
        }
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), "stored address");
    }
}
