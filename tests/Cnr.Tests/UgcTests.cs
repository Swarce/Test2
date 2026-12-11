using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Services;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Ugc;
using Cnr.Services.Profile;

namespace Cnr.Tests;

/// <summary>
/// Step 6, online-full.md §3.9: the ugc/* and bytes-storage/* services, the blob store and its GET routes, the AvatarData 8
/// ugcItems emission, custom icons and the KBE 66/67/68/70 property write-through. Synthetic bytes only (the "UGC
/// files" here are invented byte strings, gzipped where the client would gzip). The client behaviour is expected, to be
/// confirmed on a device.
/// </summary>
public sealed class UgcTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);
    private static byte[] Unhex(string h) => Convert.FromHexString(h.Replace(" ", ""));

    private sealed class Env
    {
        public readonly OnlineKit K = new();
        public readonly UgcStore Blobs;
        public readonly UgcApi Ugc;
        public readonly BytesStorageApi Storage;
        public readonly UgcGetRouter Get;
        public readonly ProfileApiHandlers Profile;
        public readonly FrontendService Fe = new();

        public Env()
        {
            Blobs = new UgcStore(K.Dir);
            var online = OnlineServices.Create(K.Config, K.Settings);
            Ugc = UgcApi.Register(Fe, K.Store, online, Blobs);
            Storage = BytesStorageApi.Register(Fe, K.Store, online, Blobs);
            Get = new UgcGetRouter(K.Store, Blobs);
            Profile = new ProfileApiHandlers(K.Store, null, K.Time);
            // Weapon and armor slots unlocked (the gem unlock gives 10).
            K.Edit(a => { a.UgcLimits[1] = 10; a.UgcLimits[7] = 10; a.UgcLimits[2] = 10; a.UgcLimits[3] = 10; });
        }

        public LocalAccount Acc => K.Acc;
        public ulong Me => K.Acc.AvatarId;

        public HttpResponse? Http(string path) => Get.TryHandle(new HttpRequest { Method = "GET", Path = path, Headers = new() });

        /// <summary>AddUserFile{type, content, initProperty, index} answered; returns (index, response bytes).</summary>
        public (uint Index, byte[] Resp) Add(uint type, byte[]? content = null, byte[]? init = null, uint index = 0)
        {
            var r = Ok(Ugc.AddUserFile(Call("AddUserFile", w =>
            {
                w.VarintField(1, type);
                if (content != null) w.LenField(2, content);
                if (init != null) w.LenField(3, init);
                w.OptVarint(4, index);
            })), "AddUserFileResponse");
            var file = FieldChunks.Payload(FieldChunks.Split(r).Items.First(c => c.Field == 2).Raw);
            return ((uint)CommonCodec.Varints(file)[2], r);
        }
    }

    private static ApiCall Call(string method, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        return new ApiCall("ugc", method, "", method + "Request", w.ToArray());
    }

    private static byte[] Ok(ApiResult r, string response)
    {
        Assert.Equal(ApiErrorCode.Success, r.Code);
        Assert.EndsWith("." + response, r.ResponseType);
        return r.Response;
    }

    private static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return ms.ToArray();
    }

    private static string Md5(byte[] b) => Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant();

    // ---- hashes and the blob store -----------------------------------------------------------------------------------

    [Fact]
    public void Managed_md5_and_sha1_match_the_platform_on_every_padding_boundary()
    {
        var rng = new Random(7);
        foreach (int n in new[] { 0, 1, 3, 55, 56, 57, 63, 64, 65, 119, 120, 1000, 70_000 })
        {
            var b = new byte[n];
            rng.NextBytes(b);
            Assert.Equal(Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant(), UgcHash.Md5Hex(b));
            Assert.Equal(Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant(), UgcHash.Sha1Hex(b));
        }
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", UgcHash.Md5Hex("abc"u8.ToArray()));
        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", UgcHash.Sha1Hex("abc"u8.ToArray()));
    }

    [Fact]
    public void Content_md5_is_of_the_gunzipped_bytes_and_empty_without_content()
    {
        var raw = Encoding.UTF8.GetBytes("synthetic weapon model");
        Assert.Equal(Md5(raw), UgcHash.ContentMd5(Gzip(raw)));
        Assert.Equal("", UgcHash.ContentMd5([]));
        Assert.Equal(Md5([1, 2, 3]), UgcHash.ContentMd5([1, 2, 3]));     // not gzip: hashed as is
    }

    [Fact]
    public void Blob_paths_never_leave_the_tree()
    {
        var store = new UgcStore(TestData.TempDir());
        foreach (var bad in new[] { "..", ".", "", "a/b", "a\\b", "x y", new string('a', 129) }) Assert.False(UgcStore.IsSafe(bad));
        Assert.True(UgcStore.IsSafe("palette"));
        Assert.Null(store.Resolve(["storage", "1", "keys", "..", "x.bin"]));
        Assert.False(store.Write(["storage", "1", "keys", "..", "x.bin"], [1]));
        Assert.True(store.Write(UgcStore.KeyedPath(1, "palette", 1), [9, 9]));
        Assert.Equal(new byte[] { 9, 9 }, store.Read(UgcStore.KeyedPath(1, "palette", 1)));
        Assert.Null(store.Read(UgcStore.KeyedPath(1, "palette", 2)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(store.Resolve(UgcStore.KeyedPath(1, "palette", 1)))!, "*.tmp"));
    }

    [Fact]
    public void Stale_temp_files_from_a_killed_write_are_removed_at_startup()
    {
        var dir = TestData.TempDir();
        var first = new UgcStore(dir);
        Assert.True(first.Write(UgcStore.FilePath(5, 2, 1), [1, 2, 3]));
        var blob = first.Resolve(UgcStore.FilePath(5, 2, 1))!;
        var ugcTmp = $"{blob}.123-abc.tmp";                                 // left behind by a process killed mid-write
        var storageDir = Path.Combine(dir, "storage", "5", "keys", "palette");
        Directory.CreateDirectory(storageDir);
        var storageTmp = Path.Combine(storageDir, "1.bin.123-def.tmp");
        var outside = Path.Combine(dir, "other.tmp");                       // not the store's tree: left alone
        foreach (var f in new[] { ugcTmp, storageTmp, outside }) File.WriteAllText(f, "partial");

        var store = new UgcStore(dir);
        Assert.False(File.Exists(ugcTmp));
        Assert.False(File.Exists(storageTmp));
        Assert.True(File.Exists(outside));
        Assert.Equal(new byte[] { 1, 2, 3 }, store.Read(UgcStore.FilePath(5, 2, 1)));
        Assert.Equal(Cnr.Core.Http.HttpServer.MaxBodyBytes, UgcStore.MaxBlobBytes);
    }

    // ---- own files ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AddUserFile_always_carries_the_file_so_the_client_wrapper_does_not_throw()
    {
        var e = new Env();
        var content = Gzip("synthetic skin texture"u8.ToArray());
        var (index, resp) = e.Add(2, content);
        Assert.Equal(1u, index);
        var f = FieldChunks.Split(resp);
        Assert.DoesNotContain(f.Items, c => c.Field == 1);                // errorCode SUCCESS (0)
        var file = new ProtoReaderFields(FieldChunks.Payload(f.Items.First(c => c.Field == 2).Raw));
        Assert.Equal(2ul, file.V(1));
        Assert.Equal(1ul, file.V(2));
        Assert.Equal(e.Me, file.V(3));
        Assert.Equal(Md5("synthetic skin texture"u8.ToArray()), file.S(4));
        Assert.Equal((ulong)OnlineKit.T0, file.V(5));
        Assert.Equal((ulong)content.Length, file.V(16));
        Assert.Contains(f.Items, c => c.Field == 3);                      // property always present
        // The content is on disk exactly as uploaded and served at User/{secret}/{avatarId}/UserFileSkin/1.
        var got = e.Http($"/User/{AccountRng.Secret(e.Me)}/{e.Me}/UserFileSkin/1");
        Assert.Equal(200, got!.Status);
        Assert.Equal(content, got.Body);
        Assert.Equal(content, e.Http($"/User//{e.Me}/UserFileSkin/1")!.Body);   // an empty secret too
        Assert.Equal(404, e.Http($"/User//{e.Me}/UserFileSkin/2")!.Status);
    }

    [Fact]
    public void AddUserFile_indexes_honour_a_free_request_and_never_reuse()
    {
        var e = new Env();
        Assert.Equal(1u, e.Add(1, init: [0x08, 0x03]).Index);
        Assert.Equal(7u, e.Add(1, index: 7).Index);
        Assert.Equal(8u, e.Add(1).Index);
        Assert.Equal(9u, e.Add(1, index: 7).Index);                        // 7 is taken
        Ok(e.Ugc.DelUserFile(Call("DelUserFile", w => { w.VarintField(1, 1); w.VarintField(2, 9); })), "DelUserFileResponse");
        Assert.Equal(10u, e.Add(1).Index);
        Assert.Equal(11u, e.Acc.Online.Ugc.NextIndex[1]);
    }

    [Fact]
    public void AddUserFile_refuses_at_the_slot_limit_and_for_an_unknown_type()
    {
        var e = new Env();
        e.K.Edit(a => a.UgcLimits[12] = 1);
        e.Add(12);
        var full = Ok(e.Ugc.AddUserFile(Call("AddUserFile", w => w.VarintField(1, 12))), "AddUserFileResponse");
        Assert.Equal("0802", Hex(full));                                   // QUANTITY_LIMITED
        Assert.Equal("0802", Hex(Ok(e.Ugc.AddUserFile(Call("AddUserFile", w => w.VarintField(1, 9))), "AddUserFileResponse"))); // locked (0 slots)
        Assert.Equal("0803", Hex(Ok(e.Ugc.AddUserFile(Call("AddUserFile", w => w.VarintField(1, 13))), "AddUserFileResponse")));
        Assert.Single(e.Acc.Online.Ugc.Files);
    }

    [Fact]
    public void AddUserFile_refuses_an_initProperty_over_the_per_file_cap()
    {
        var e = new Env();
        var over = new byte[UgcRules.MaxPropertyBytes + 1];
        var r = Ok(e.Ugc.AddUserFile(Call("AddUserFile", w => { w.VarintField(1, 1); w.LenField(3, over); })), "AddUserFileResponse");
        Assert.Equal("0802", Hex(r));                                      // QUANTITY_LIMITED, nothing stored
        Assert.Empty(e.Acc.Online.Ugc.Files);
        e.Add(1, init: new byte[UgcRules.MaxPropertyBytes]);               // exactly at the cap: accepted
        Assert.Equal(UgcRules.MaxPropertyBytes, Assert.Single(e.Acc.Online.Ugc.Files).Property.Length);
    }

    [Fact]
    public void Write_through_keeps_the_property_when_the_edit_would_pass_the_cap()
    {
        var e = new Env();
        // A well-formed WeaponProperty at the cap: field 20 (length-delimited) filling it.
        var w = new ProtoWriter();
        w.LenField(20, new byte[UgcRules.MaxPropertyBytes - 4]);       // 2-byte tag + 2-byte length
        var atCap = w.ToArray();
        Assert.Equal(UgcRules.MaxPropertyBytes, atCap.Length);
        var (i, _) = e.Add(1, init: atCap);
        var r = e.K.Method(66, k => { k.U32(i); k.I32(50); });            // adds aimRate / maxAimRate
        Assert.Single(r.Pushes);                                           // the reply still goes out
        Assert.Contains("over the cap, kept", r.Log);
        Assert.Equal(atCap, e.Acc.Online.Ugc.Files[0].Property);
    }

    [Fact]
    public void Login_ugcItems_leave_out_property_maps_past_the_login_budget()
    {
        var e = new Env();
        e.K.Edit(a => { a.UgcLimits[1] = 150; a.UgcLimits[2] = 150; });
        for (int n = 0; n < 6; n++) e.Add(1, init: new byte[UgcRules.MaxPropertyBytes]);   // 24 KB of weapon properties
        e.Add(2, init: [0x08, 0x01]);                                                         // one small skin property
        var w = new ProtoWriter();
        var leftOut = AvatarProfileCodec.WriteUgcItems(w, e.Acc.UgcLimits, e.Acc.Online.Ugc);
        Assert.Equal([1u], leftOut);
        Assert.True(w.ToArray().Length < 1024, $"ugcItems {w.ToArray().Length} B");
        var entries = FieldChunks.Split(w.ToArray()).Items.Select(c => FieldChunks.Split(FieldChunks.Payload(c.Raw))).ToList();
        // type 1: {1 limit 150, 2 nextId 7} only; type 2 still carries its map (oneof 4).
        var t1 = FieldChunks.Split(FieldChunks.Payload(entries[0].Items.First(c => c.Field == 2).Raw));
        Assert.Equal([1, 2], t1.Items.Select(c => c.Field).ToArray());
        var t2 = FieldChunks.Split(FieldChunks.Payload(entries[1].Items.First(c => c.Field == 2).Raw));
        Assert.Contains(4, t2.Items.Select(c => c.Field));
        // Unbudgeted single-type encoding still writes the whole map.
        Assert.True(UgcCodec.UgcItemValue(1, 150, e.Acc.Online.Ugc).Length > 6 * UgcRules.MaxPropertyBytes);
    }

    [Fact]
    public void ModUserFile_replaces_the_content_and_resets_the_review()
    {
        var e = new Env();
        var (i, _) = e.Add(3, Gzip("map v1"u8.ToArray()));
        Ok(e.Ugc.AddCheckContents(Call("AddCheckContents", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "AddCheckContentsResponse");
        Assert.Equal(UgcApi.Checked, e.Acc.Online.Ugc.Files[0].CheckStatus);
        e.K.Time.Now = e.K.Time.Now.AddSeconds(60);
        var v2 = Gzip("map v2, longer"u8.ToArray());
        var resp = Ok(e.Ugc.ModUserFile(Call("ModUserFile", w => { w.VarintField(1, 3); w.VarintField(2, i); w.LenField(3, v2); })), "ModUserFileResponse");
        var r = new ProtoReaderFields(resp);
        Assert.Equal(1ul, r.V(1));
        Assert.Equal(Md5("map v2, longer"u8.ToArray()), r.S(2));
        Assert.Equal((ulong)OnlineKit.T0 + 60, r.V(3));
        Assert.Equal((ulong)v2.Length, r.V(4));
        Assert.Equal(0, e.Acc.Online.Ugc.Files[0].CheckStatus);
        Assert.Equal(v2, e.Http($"/User//{e.Me}/UserFileMap/{i}")!.Body);
        // Unknown file: isSuccess=false (empty message).
        Assert.Empty(Ok(e.Ugc.ModUserFile(Call("ModUserFile", w => { w.VarintField(1, 3); w.VarintField(2, 99); })), "ModUserFileResponse"));
    }

    [Fact]
    public void DelUserFile_always_writes_the_rewards_field_and_drops_the_blob()
    {
        var e = new Env();
        var (i, _) = e.Add(1, Gzip([1, 2, 3]));
        var resp = Ok(e.Ugc.DelUserFile(Call("DelUserFile", w => { w.VarintField(1, 1); w.VarintField(2, i); })), "DelUserFileResponse");
        Assert.Equal("08011a00", Hex(resp));
        Assert.Empty(e.Acc.Online.Ugc.Files);
        Assert.Equal(404, e.Http($"/User//{e.Me}/UserFileWeapon/{i}")!.Status);
    }

    [Fact]
    public void GetUserFile_and_CheckUserFilesState_report_the_stored_rows()
    {
        var e = new Env();
        e.Add(7, init: [0x08, 0x01]);
        e.Add(7);
        var all = Ok(e.Ugc.GetUserFile(Call("GetUserFile", w => { w.VarintField(1, 1); w.VarintField(2, 7); })), "GetUserFileResponse");
        Assert.Equal(2, FieldChunks.Split(all).Items.Count(c => c.Field == 2));
        var one = Ok(e.Ugc.GetUserFile(Call("GetUserFile", w => { w.VarintField(2, 7); w.VarintField(3, 2); })), "GetUserFileResponse");
        Assert.Single(FieldChunks.Split(one).Items);
        Ok(e.Ugc.AddCheckContents(Call("AddCheckContents", w => { w.VarintField(1, 7); w.VarintField(2, 2); })), "AddCheckContentsResponse");
        // checkFiles {7: {indexes [2, 5]}} -> results {7: [{index 2, checkStatus Checked}]} (index 5 does not exist).
        var req = new ProtoWriter();
        var idx = new ProtoWriter(); idx.PackedUInt32(1, [2, 5]);
        var entry = new ProtoWriter(); entry.VarintField(1, 7); entry.LenField(2, idx.ToArray());
        req.LenField(1, entry.ToArray());
        var state = Ok(e.Ugc.CheckUserFilesState(new ApiCall("ugc", "CheckUserFilesState", "", "", req.ToArray())), "CheckUserFilesStateResponse");
        Assert.Equal("0a0a" + "0807" + "1206" + "0a04" + "0802" + "3002", Hex(state));
    }

    // ---- login emission ----------------------------------------------------------------------------------------------

    [Fact]
    public void Login_ugcItems_carry_nextId_and_the_property_map_of_each_type()
    {
        var e = new Env();
        e.K.Edit(a => { a.UgcLimits.Clear(); a.UgcLimits[1] = 10; });
        string before = OnlineKit.Chunks(e.K.Login(), 8);
        var plain = new ProtoWriter();
        AvatarProfileCodec.WriteUgcItems(plain, new Dictionary<uint, uint> { [1] = 10 });
        Assert.Equal(Hex(plain.ToArray()), before);                         // untouched UGC: the old bytes
        e.Add(1, init: [0x08, 0x03]);                                       // WeaponProperty{type 3}
        string after = OnlineKit.Chunks(e.K.Login(), 8);
        // type 1: {1 limit 10, 2 nextId 2, 3 weapons {1 {1 index 1, 2 property 0803}}}
        Assert.StartsWith("4212" + "0801" + "120e" + "080a" + "1002" + "1a08" + "0a06" + "0801" + "1202" + "0803", after);
        Assert.Equal(Hex(plain.ToArray())[16..], after[40..]);              // the other seeded types unchanged
    }

    [Fact]
    public void Login_emits_an_unseeded_type_only_once_it_holds_files()
    {
        var e = new Env();
        Assert.DoesNotContain("42060805", OnlineKit.Chunks(e.K.Login(), 8));
        e.Add(5, Gzip("icon"u8.ToArray()));                                 // custom user icon
        // type 5: {2 nextId 2, 6 userIcons {1 {1 index 1, 2 UserIconProperty{}}}}
        Assert.Contains("420e" + "0805" + "120a" + "1002" + "3206" + "0a04" + "0801" + "1200", OnlineKit.Chunks(e.K.Login(), 8));
    }

    // ---- KBE write-through ---------------------------------------------------------------------------------------------

    [Fact]
    public void Custom_weapon_methods_mirror_the_property_the_client_now_holds()
    {
        var e = new Env();
        var (i, _) = e.Add(1, init: [0x08, 0x03]);
        // 66 aim rate 50 -> alias 94 (200, id, 50); WeaponProperty.aimRate (11) and maxAimRate (17) = 50.
        var r66 = e.K.Method(66, w => { w.U32(i); w.I32(50); });
        Assert.Equal(94, r66.Pushes.Single().Alias);
        Assert.Equal(Hex(new KbeWriterHelper().I32(200).U32(i).I32(50).Bytes), Hex(r66.Pushes[0].Args));
        Assert.Equal("08035832880132", Hex(e.Acc.Online.Ugc.Files[0].Property));
        // 68 level 5 -> extraData (16).level (2) = 5.
        var r68 = e.K.Method(68, w => { w.U32(i); w.I32(5); w.I32(1); });
        Assert.Equal(95, r68.Pushes.Single().Alias);
        Assert.Equal("08035832" + "8201021005" + "880132", Hex(e.Acc.Online.Ugc.Files[0].Property));
        // 67 reset: the echoed blob replaces the property.
        var r67 = e.K.Method(67, w => { w.U32(i); w.U8(1); w.Blob([0x08, 0x07]); });
        Assert.Equal(77, r67.Pushes.Single().Alias);
        Assert.Equal("0807", Hex(e.Acc.Online.Ugc.Files[0].Property));
        // An unknown index still gets its echo; nothing is invented.
        var miss = e.K.Method(66, w => { w.U32(99); w.I32(1); });
        Assert.Contains("unknown", miss.Log);
        Assert.Single(e.Acc.Online.Ugc.Files);
    }

    [Fact]
    public void Custom_armor_activation_stores_the_fresh_ArmorProperty_and_the_login_emits_it()
    {
        var e = new Env();
        var (i, _) = e.Add(7, init: []);
        var r = e.K.Method(70, w => { w.U32(i); w.I32(2); });
        Assert.Equal(2, r.Pushes.Single().Alias);
        Assert.Equal("080110022803", Hex(e.Acc.Online.Ugc.Files[0].Property));    // level 1, type 2, maxItemNum 3
        Assert.Equal(2u, e.Acc.Online.Equip.CustomArmorTypes[i]);                  // the store row still persists the type
        // type 7: {1 limit 10, 2 nextId 2, 8 armors {1 {1 index 1, 2 ArmorProperty}}}
        Assert.Contains("4216" + "0807" + "1212" + "080a" + "1002" + "420c" + "0a0a" + "0801" + "1206" + "080110022803", OnlineKit.Chunks(e.K.Login(), 8));
    }

    [Fact]
    public void ActiveAndEquipCustomSkin_sets_level_1_for_a_known_skin_and_refuses_otherwise()
    {
        var e = new Env();
        Assert.Empty(e.K.Common("ActiveAndEquipCustomSkinRequest", w => w.VarintField(1, 4)).Value);
        var (i, _) = e.Add(2, Gzip([5]));
        Assert.Equal("0801", Hex(e.K.Common("ActiveAndEquipCustomSkinRequest", w => w.VarintField(1, i)).Value));
        Assert.Equal("0801", Hex(e.Acc.Online.Ugc.Files[0].Property));
    }

    // ---- sharing, copies, rooms --------------------------------------------------------------------------------------

    [Fact]
    public void Shares_form_a_local_gallery_and_CopyShareFile_makes_a_new_own_file()
    {
        var e = new Env();
        var content = Gzip("shared map"u8.ToArray());
        var (i, _) = e.Add(3, content, init: []);
        var shot = new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2 };
        var sh = Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w =>
        {
            w.VarintField(1, 3); w.VarintField(2, i); w.LenField(3, "Harbor Run"u8.ToArray()); w.LenField(6, "first"u8.ToArray());
            w.LenField(8, shot);
        })), "AddOrUpdateShareFileResponse");
        var r = new ProtoReaderFields(sh);
        ulong shareId = r.V(2);
        Assert.Equal(UgcRules.ShareId(e.Me, 1), shareId);
        Assert.Equal(1ul, r.V(3));
        Assert.Equal(content, e.Http($"/Share/Data/UserFileMap/{shareId}")!.Body);
        Assert.Equal(shot, e.Http($"/Share/Preview/UserFileMap/{shareId}")!.Body);
        // Search by keyword, the counter per type, the version history.
        var found = Ok(e.Ugc.SearchShareFile(Call("SearchShareFile", w => { w.VarintField(1, 3); w.LenField(3, "harbor"u8.ToArray()); w.VarintField(4, e.Me); })), "SearchShareFileResponse");
        Assert.Single(FieldChunks.Split(found).Items, c => c.Field == 2);
        Assert.Empty(Ok(e.Ugc.SearchShareFile(Call("SearchShareFile", w => w.VarintField(4, 12345))), "SearchShareFileResponse"));
        Assert.Equal("0a040803" + "1001", Hex(Ok(e.Ugc.GetShareFileCounter(Call("GetShareFileCounter", w => w.VarintField(1, e.Me))), "GetShareFileCounterResponse")));
        // Copy: a new map file (index 2) with the snapshot, flagged downloaded; downloads + 1.
        var cp = Ok(e.Ugc.CopyShareFile(Call("CopyShareFile", w => w.VarintField(1, shareId))), "CopyShareFileResponse");
        var cf = FieldChunks.Split(cp);
        Assert.DoesNotContain(cf.Items, c => c.Field == 1);
        var file = new ProtoReaderFields(FieldChunks.Payload(cf.Items.First(c => c.Field == 2).Raw));
        Assert.Equal((3ul, 2ul, 1ul), (file.V(1), file.V(2), file.V(7)));
        Assert.Equal(Md5("shared map"u8.ToArray()), file.S(4));
        Assert.Equal(content, e.Http($"/User//{e.Me}/UserFileMap/2")!.Body);
        Assert.Equal(1u, e.Acc.Online.Ugc.Shares[0].Downloads);
        // Unknown share: TARGET_FILE_INVALID, no file.
        Assert.Equal("0801", Hex(Ok(e.Ugc.CopyShareFile(Call("CopyShareFile", w => w.VarintField(1, 77))), "CopyShareFileResponse")));
        // Cancel: the share and its snapshots go.
        Assert.Empty(Ok(e.Ugc.CancelShareFile(Call("CancelShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "CancelShareFileResponse"));
        Assert.Equal(404, e.Http($"/Share/Data/UserFileMap/{shareId}")!.Status);
        Assert.Equal("0802", Hex(Ok(e.Ugc.CancelShareFile(Call("CancelShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "CancelShareFileResponse")));
    }

    [Fact]
    public void Cancelling_a_share_also_forgets_the_players_rating_of_it()
    {
        // polish ugc-live-08: share ids are never reused, so a rating of a cancelled share was kept forever
        var e = new Env();
        var (i, _) = e.Add(3, Gzip("rated map"u8.ToArray()), init: []);
        ulong shareId = new ProtoReaderFields(Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "AddOrUpdateShareFileResponse")).V(2);
        Assert.Equal("0801", Hex(Ok(e.Ugc.RateShareFile(Call("RateShareFile", w => { w.VarintField(1, shareId); w.VarintField(2, 4); })), "RateShareFileResponse")));
        Assert.Equal(4, e.Acc.Online.Ugc.Rated[shareId]);
        Assert.Empty(Ok(e.Ugc.CancelShareFile(Call("CancelShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "CancelShareFileResponse"));
        Assert.False(e.Acc.Online.Ugc.Rated.ContainsKey(shareId));
    }

    [Fact]
    public void BatchDownloadShareFiles_serves_own_snapshots_and_skips_foreign_local_ids()
    {
        var e = new Env();
        var content = Gzip("batch map"u8.ToArray());
        var (i, _) = e.Add(3, content, init: []);
        ulong shareId = new ProtoReaderFields(Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "AddOrUpdateShareFileResponse")).V(2);
        var resp = Ok(e.Ugc.BatchDownloadShareFiles(Call("BatchDownloadShareFiles", w => { w.VarintField(1, shareId); w.VarintField(1, 77); w.VarintField(1, shareId); })), "BatchDownloadShareFilesResponse");
        var entry = FieldChunks.Payload(Assert.Single(FieldChunks.Split(resp).Items, c => c.Field == 1).Raw);
        Assert.Equal(shareId, new ProtoReaderFields(entry).V(1));
        Assert.Equal(content, CommonCodec.ReadFields(entry).Single(f => f.Field == 2).Bytes);
    }

    [Fact]
    public void Version_history_cursor_is_a_version_bound_not_an_offset()
    {
        // polish tier 1, A4: the panel opens with {isIncreasing false, cursorId 0xFFFFFFFF, count 10}
        var e = new Env();
        var (i, _) = e.Add(3, Gzip("history map"u8.ToArray()), init: []);
        ulong shareId = new ProtoReaderFields(Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w => { w.VarintField(1, 3); w.VarintField(2, i); })), "AddOrUpdateShareFileResponse")).V(2);
        e.K.Edit(a =>
        {
            var share = a.Online.Ugc.Shares.Single(s => s.ShareId == shareId);
            share.History.Clear();
            for (uint v = 1; v <= 5; v++) share.History.Add(new UgcShareVersion { Version = v, Info = $"v{v}", CreateTime = 1_700_000_000 + v });
        });
        string Page(bool inc, uint cursor, int count)
        {
            var r = Ok(e.Ugc.GetShareFileVersionInfo(Call("GetShareFileVersionInfo", w =>
            {
                w.VarintField(1, shareId); w.OptBool(2, inc); w.OptVarint(3, cursor); w.OptVarint(4, (ulong)count);
            })), "GetShareFileVersionInfoResponse");
            var fs = CommonCodec.ReadFields(r);
            return string.Join(",", fs.Where(f => f.Field == 2).Select(f => CommonCodec.Varints(f.Bytes)[1]))
                + (fs.Any(f => f.Field == 1 && f.Varint == 1) ? " more" : "");
        }
        Assert.Equal("5,4,3 more", Page(false, 0xFFFFFFFF, 3));
        Assert.Equal("2,1", Page(false, 3, 3));
        Assert.Equal("3,4,5", Page(true, 2, 3));
        Assert.Equal("1,2 more", Page(true, 0, 2));
        Assert.Equal("5,4,3,2,1", Page(false, 0, 10));                    // 0 also means "from the newest"
        Assert.Equal("", Page(false, 1, 10));
    }

    [Fact]
    public void Official_suit_config_item_ids_are_mapped_and_the_other_bytes_kept()
    {
        // polish tier 1, A1: ShareFileData 23 SuitConfig{1 items rep SuitItem{1 shareId, 2 type, 3 subType}}
        static byte[] Item(ulong id, ulong type, ulong sub) { var w = new ProtoWriter(); w.OptVarint(1, id); w.OptVarint(2, type); w.OptVarint(3, sub); return w.ToArray(); }
        var cfg = new ProtoWriter();
        cfg.LenField(1, Item(3_777_101, 1, 4));
        cfg.LenField(1, Item(3_777_102, 7, 0));
        cfg.LenField(1, Item(0, 2, 1));                                    // cannot be mapped: dropped
        cfg.LenField(1, Item(OfficialIds.Base + 5, 2, 1));                 // at or above 2^52: dropped
        cfg.LenField(1, Item(3_777_103, 2, 9));
        cfg.OptVarint(2, 42);                                              // an unknown config field, kept
        var share = new ProtoWriter();
        share.OptVarint(1, 900_001);
        share.OptVarint(6, UgcRules.Suit);
        share.LenField(23, cfg.ToArray());
        var served = OfficialRewrite.Share(share.ToArray(), null)!;
        var config = CommonCodec.ReadFields(served).Single(f => f.Field == 23).Bytes;
        var items = CommonCodec.ReadFields(config).Where(f => f.Field == 1).Select(f => f.Bytes).ToList();
        Assert.Equal([OfficialIds.Base + 3_777_101, OfficialIds.Base + 3_777_102, OfficialIds.Base + 3_777_103],
            items.Select(b => CommonCodec.Varints(b)[1]));
        Assert.Equal([(1ul, 4ul), (7ul, 0ul), (2ul, 9ul)], items.Select(b => (CommonCodec.Varints(b).GetValueOrDefault(2), CommonCodec.Varints(b).GetValueOrDefault(3))));
        Assert.Equal(42ul, CommonCodec.Varints(config)[2]);
        Assert.Equal(OfficialIds.Base + 900_001, CommonCodec.Varints(served)[1]);
        // field 23 of any other type is left as sent
        var weapon = new ProtoWriter();
        weapon.OptVarint(1, 900_002);
        weapon.OptVarint(6, UgcRules.Weapon);
        weapon.LenField(23, cfg.ToArray());
        Assert.Equal(cfg.ToArray(), CommonCodec.ReadFields(OfficialRewrite.Share(weapon.ToArray(), null)!).Single(f => f.Field == 23).Bytes);
    }

    [Fact]
    public void MakeSuit_honours_a_free_index_refuses_when_the_slots_are_full_and_DropSuit_removes_it()
    {
        var e = new Env();
        var made = Ok(e.Ugc.MakeSuit(Call("MakeSuit", w => { w.VarintField(1, 5); w.LenField(4, "Night Ops"u8.ToArray()); })), "MakeSuitResponse");
        var r = new ProtoReaderFields(made);
        Assert.Equal(1ul, r.V(1));                                                  // isSuccess
        var file = new ProtoReaderFields(FieldChunks.Payload(FieldChunks.Split(made).Items.First(c => c.Field == 2).Raw));
        Assert.Equal((ulong)UgcRules.Suit, file.V(1));
        Assert.Equal(5ul, file.V(2));
        Assert.Contains(FieldChunks.Split(made).Items, c => c.Field == 3);         // the (empty) SuitProperty is present
        var suit = Assert.Single(e.Acc.Online.Ugc.Files, f => f.Type == UgcRules.Suit);
        Assert.Equal((5u, "Night Ops"), (suit.Index, suit.Name));
        // DropSuit removes it
        Assert.Equal("0801", Hex(Ok(e.Ugc.DropSuit(Call("DropSuit", w => w.VarintField(1, 5))), "DropSuitResponse")));
        Assert.DoesNotContain(e.Acc.Online.Ugc.Files, f => f.Type == UgcRules.Suit);
        // every suit slot taken: isSuccess false, nothing stored
        e.K.Edit(a => { for (uint n = 1; n <= UgcRules.Limit(a, UgcRules.Suit); n++) a.Online.Ugc.Files.Add(new UgcFile { Type = UgcRules.Suit, Index = 100 + n }); });
        int before = e.Acc.Online.Ugc.Files.Count;
        Assert.Empty(Ok(e.Ugc.MakeSuit(Call("MakeSuit", w => w.VarintField(1, 1))), "MakeSuitResponse"));
        Assert.Equal(before, e.Acc.Online.Ugc.Files.Count);
    }

    [Fact]
    public void AddUserFollow_at_the_follow_cap_answers_not_permitted_but_an_existing_follow_still_succeeds()
    {
        // polish ugc-live-07: at the cap nothing was stored, but the answer said success
        var e = new Env();
        ulong creator = OfficialIds.Base + 9_000;
        e.K.Edit(a =>
        {
            for (int n = 0; n < UgcRules.MaxFollows; n++)
                a.Online.Ugc.Follows.Add(new UgcFollow { Type = 2, FollowId = creator + (ulong)n });
        });
        var full = Ok(e.Ugc.AddUserFollow(Call("AddUserFollow", w => { w.VarintField(1, 2); w.VarintField(2, creator + 500); })), "AddUserFollowResponse");
        Assert.Equal("08" + UgcApi.FollowNotPermitted.ToString("x2"), Hex(full));
        Assert.Equal(UgcRules.MaxFollows, e.Acc.Online.Ugc.Follows.Count);
        var again = Ok(e.Ugc.AddUserFollow(Call("AddUserFollow", w => { w.VarintField(1, 2); w.VarintField(2, creator + 3); })), "AddUserFollowResponse");
        Assert.DoesNotContain(FieldChunks.Split(again).Items, c => c.Field == 1);   // errorCode SUCCESS
        Assert.Contains(FieldChunks.Split(again).Items, c => c.Field == 2);
    }

    [Fact]
    public void Shadow_files_snapshot_an_own_map_for_a_room()
    {
        var e = new Env();
        var content = Gzip("room map"u8.ToArray());
        var (i, _) = e.Add(3, content);
        var resp = Ok(e.Ugc.AddShadowFile(Call("AddShadowFile", w => { w.VarintField(1, 3); w.VarintField(2, i); w.LenField(3, "room"u8.ToArray()); })), "AddShadowFileResponse");
        var r = new ProtoReaderFields(resp);
        Assert.Equal(0ul, r.V(1));
        Assert.Equal(UgcRules.ShadowId(e.Me, 1), r.V(2));
        Assert.Equal(1ul, r.V(3));
        Assert.Equal(Md5("room map"u8.ToArray()), r.S(6));
        Assert.Equal(content, e.Http($"/Shadow/Data/UserFileMap/{r.V(2)}")!.Body);
        Assert.Equal("0801", Hex(Ok(e.Ugc.AddShadowFile(Call("AddShadowFile", w => { w.VarintField(1, 3); w.VarintField(2, 42); })), "AddShadowFileResponse")));
        var copy = Ok(e.Ugc.CopyShadowFile(Call("CopyShadowFile", w => w.VarintField(1, r.V(2)))), "CopyShadowFileResponse");
        Assert.Contains(FieldChunks.Split(copy).Items, c => c.Field == 2);
        Assert.Equal(2, e.Acc.Online.Ugc.Files.Count);
    }

    // ---- polled at every login -----------------------------------------------------------------------------------------

    [Fact]
    public void Login_polls_answer_typed()
    {
        var e = new Env();
        Assert.Empty(Ok(e.Fe.Dispatch(Call("HintLogin")), "HintLoginResponse"));
        Assert.Empty(Ok(e.Fe.Dispatch(Call("CheckIfInBlacklist", w => w.VarintField(1, 5))), "CheckIfInBlacklistResponse"));
        Assert.Equal("0801", Hex(Ok(e.Fe.Dispatch(Call("GetElectionLikes")), "GetElectionLikesResponse")));   // NOT_IN_ELECTION
        var likes = Ok(e.Ugc.GetRecommendLikes(Call("GetRecommendLikes")), "GetRecommendLikesResponse");
        Assert.Equal(Periods.DayStart((ulong)OnlineKit.T0), new ProtoReaderFields(likes).V(1));
        Assert.Equal("08011200", Hex(Ok(e.Ugc.AutoTakeRewardHint(Call("AutoTakeRewardHint", w => w.PackedUInt32(1, [32, 33]))), "AutoTakeRewardHintResponse")));
        var status = Ok(e.Ugc.GetBattleSeasonMapStatus(Call("GetBattleSeasonMapStatus")), "GetBattleSeasonMapStatusResponse");
        Assert.Equal(UgcRules.WeekFlag((ulong)OnlineKit.T0), (uint)new ProtoReaderFields(status).V(1));
        Ok(e.Ugc.VoteBattleSeasonMap(Call("VoteBattleSeasonMap", w => w.VarintField(2, 555))), "VoteBattleSeasonMapResponse");
        // A repeat vote answers the same and does not rewrite accounts.json (a save would rotate the backups).
        var bak1 = Path.Combine(e.K.Dir, "accounts.json.bak1");
        var before = File.ReadAllBytes(bak1);
        Ok(e.Ugc.VoteBattleSeasonMap(Call("VoteBattleSeasonMap", w => w.VarintField(2, 555))), "VoteBattleSeasonMapResponse");
        Assert.Equal(before, File.ReadAllBytes(bak1));
        status = Ok(e.Ugc.GetBattleSeasonMapStatus(Call("GetBattleSeasonMapStatus")), "GetBattleSeasonMapStatusResponse");
        Assert.Equal(555ul, new ProtoReaderFields(status).V(2));
        var score = Ok(e.Ugc.GetRewardScore(Call("GetRewardScore", w => w.VarintField(1, 1))), "GetRewardScoreResponse");
        Assert.Equal("0a04" + "0801" + "2200", Hex(score));                 // rewards always written
    }

    [Fact]
    public void Recommendations_are_one_per_type_and_come_back_in_GetRecommendLikes()
    {
        var e = new Env();
        var (i, _) = e.Add(2, Gzip([1]));
        var sh = new ProtoReaderFields(Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w => { w.VarintField(1, 2); w.VarintField(2, i); })), "AddOrUpdateShareFileResponse")).V(2);
        Assert.Equal("1002", Hex(Ok(e.Ugc.AddRecommend(Call("AddRecommend", w => w.VarintField(1, sh))), "AddRecommendResponse")));
        var likes = Ok(e.Ugc.GetRecommendLikes(Call("GetRecommendLikes")), "GetRecommendLikesResponse");
        var entry = FieldChunks.Payload(FieldChunks.Split(likes).Items.Single(c => c.Field == 2).Raw);
        Assert.Equal((2ul, sh), (CommonCodec.Varints(entry)[1], CommonCodec.Varints(entry)[2]));
        Assert.Equal("0801", Hex(Ok(e.Ugc.AddRecommend(Call("AddRecommend", w => w.VarintField(1, 1))), "AddRecommendResponse")));
    }

    // ---- custom icons --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_custom_user_icon_needs_its_file_and_is_served_with_its_md5()
    {
        var e = new Env();
        var refused = e.Profile.SetUserIcon(new ApiCall("ugc", "SetUserIcon", "", "", Unhex("08feffffffffffffffff01")));  // iconId -2
        Assert.Equal("1002", Hex(refused.Response));                       // isSuccess=false, FileNotExists
        Assert.Equal(0, e.Acc.IconId);
        var icon = Gzip("synthetic icon image"u8.ToArray());
        var (i, _) = e.Add(5, icon);
        Assert.Equal(1u, i);
        var ok = e.Profile.SetUserIcon(new ApiCall("ugc", "SetUserIcon", "", "", Unhex("08ffffffffffffffffff01")));        // iconId -1
        Assert.Equal("08011001", Hex(ok.Response));
        Assert.Equal(-1, e.Acc.IconId);
        var served = e.Http($"/Show/UserFileUserIcon/{e.Me}")!;
        Assert.Equal(icon, served.Body);
        var info = new ProtoReaderFields(ProfileApiCodec.AvatarInfo(e.Acc));
        Assert.Equal(Md5(served.Body), info.S(5));
        // Back to a system icon: no MD5, nothing served.
        e.Profile.SetUserIcon(new ApiCall("ugc", "SetUserIcon", "", "", Unhex("0803")));
        Assert.Equal("", new ProtoReaderFields(ProfileApiCodec.AvatarInfo(e.Acc)).S(5));
        Assert.Equal(404, e.Http($"/Show/UserFileUserIcon/{e.Me}")!.Status);
    }

    // ---- the S3 paths exactly as the client builds them ------------------------------------------------------------------

    /// <summary>A mirror of the client's C# enum (skeleton Riovox.Protocol/.../Enum/UserFileType.cs): its field names are
    /// what System.Enum::ToString() returns in the client's path builders.</summary>
    private enum UserFileType
    {
        UserFileUnknown = 0, UserFileWeapon = 1, UserFileSkin = 2, UserFileMap = 3, UserFileWeaponModel = 4, UserFileUserIcon = 5,
        UserFileGuildIcon = 6, UserFileArmor = 7, UserFileSuit = 8, UserFileMapPrefab = 9, UserFileWeaponPrefab = 10,
        UserFileArmorModel = 11, UserFileSticker = 12,
    }

    /// <summary>
    /// The client's UgcService path builders, re-done with the same format strings (UgcService::Init 0x3E0210C, fields
    /// +0x30 / +0x38 / +0x40 / +0x48) and the same arguments, each type passed through Enum.ToString():
    /// GetUserFilePath 0x3E038F8 (secret, avatarId, type, index), GetShowFilePath 0x3E03B70 (type, id), GetShareFilePath
    /// 0x3E03CA0 and GetShadowFilePath 0x3E03E10 (isPreview ? "Preview" : "Data", type, id). The S3 base is
    /// <c>"{0}://{1}/"</c>, so the request path is "/" + the result.
    /// </summary>
    private static class ClientPath
    {
        public static string User(ulong avatarId, string secret, UserFileType type, uint index)
            => "/" + string.Format("User/{0}/{1}/{2}/{3}", secret, avatarId, type.ToString(), index);
        public static string Show(UserFileType type, ulong id) => "/" + string.Format("Show/{0}/{1}", type.ToString(), id);
        public static string Share(UserFileType type, ulong id, bool isPreview)
            => "/" + string.Format("Share/{0}/{1}/{2}", isPreview ? "Preview" : "Data", type.ToString(), id);
        public static string Shadow(UserFileType type, ulong id, bool isPreview)
            => "/" + string.Format("Shadow/{0}/{1}/{2}", isPreview ? "Preview" : "Data", type.ToString(), id);
    }

    [Fact]
    public void Type_segments_are_the_client_enum_names_and_the_proto_names_are_still_accepted()
    {
        foreach (var t in Enum.GetValues<UserFileType>())
        {
            Assert.Equal(t.ToString(), UgcRules.TypeNames[(int)t]);
            Assert.Equal("UserFile_" + t.ToString()["UserFile".Length..], UgcRules.ProtoTypeNames[(int)t]);
            if (t == UserFileType.UserFileUnknown) continue;
            Assert.Equal((uint)t, UgcRules.TypeOf(t.ToString()));
            Assert.Equal((uint)t, UgcRules.TypeOf(UgcRules.ProtoTypeNames[(int)t]));
        }
        Assert.Equal(13, UgcRules.TypeNames.Length);
        Assert.Equal("/Share/Data/UserFileWeapon/7", ClientPath.Share(UserFileType.UserFileWeapon, 7, false));
        Assert.Equal("/Shadow/Preview/UserFileMap/8", ClientPath.Shadow(UserFileType.UserFileMap, 8, true));
        Assert.Equal("/Show/UserFileUserIcon/9", ClientPath.Show(UserFileType.UserFileUserIcon, 9));
        Assert.Equal("/User//10/UserFileSticker/2", ClientPath.User(10, "", UserFileType.UserFileSticker, 2));
        foreach (var bad in new[] { "UserFileUnknown", "UserFile_Unknown", "userfileweapon", "USERFILEWEAPON", "UserFileWeapon ",
                                     "Weapon", "UserFileStickers", "1", "13", "" })
            Assert.Null(UgcRules.TypeOf(bad));
    }

    [Fact]
    public void The_router_serves_every_path_family_at_the_url_the_client_builds()
    {
        var e = new Env();
        string secret = AccountRng.Secret(e.Me);

        // User/{secret}/{avatarId}/{type}/{index}: own files of several types, with the real secret and with an empty one.
        var weapon = Gzip("synthetic weapon"u8.ToArray());
        var skin = Gzip("synthetic skin"u8.ToArray());
        var (wi, _) = e.Add(1, weapon);
        var (si, _) = e.Add(2, skin);
        Assert.Equal(weapon, e.Http(ClientPath.User(e.Me, secret, UserFileType.UserFileWeapon, wi))!.Body);
        Assert.Equal(weapon, e.Http(ClientPath.User(e.Me, "", UserFileType.UserFileWeapon, wi))!.Body);
        Assert.Equal(skin, e.Http(ClientPath.User(e.Me, secret, UserFileType.UserFileSkin, si))!.Body);
        Assert.Equal(404, e.Http(ClientPath.User(e.Me, secret, UserFileType.UserFileSkin, si + 1))!.Status);
        Assert.Equal(404, e.Http(ClientPath.User(e.Me, secret, UserFileType.UserFileUnknown, wi))!.Status);
        Assert.Equal(weapon, e.Http($"/User/{secret}/{e.Me}/UserFile_Weapon/{wi}")!.Body);    // the proto spelling, defensively

        // Share/{Data|Preview}/{type}/{shareId}.
        var map = Gzip("synthetic map"u8.ToArray());
        var (mi, _) = e.Add(3, map, init: []);
        var shot = new byte[] { 0x89, 0x50, 0x4e, 0x47, 9, 9 };
        var sh = Ok(e.Ugc.AddOrUpdateShareFile(Call("AddOrUpdateShareFile", w =>
        {
            w.VarintField(1, 3); w.VarintField(2, mi); w.LenField(3, "Synthetic"u8.ToArray()); w.LenField(8, shot);
        })), "AddOrUpdateShareFileResponse");
        ulong shareId = new ProtoReaderFields(sh).V(2);
        Assert.Equal(map, e.Http(ClientPath.Share(UserFileType.UserFileMap, shareId, false))!.Body);
        Assert.Equal(shot, e.Http(ClientPath.Share(UserFileType.UserFileMap, shareId, true))!.Body);
        Assert.Equal(map, e.Http($"/Share/Data/UserFile_Map/{shareId}")!.Body);
        Assert.Equal(404, e.Http($"/Share/Data/Map/{shareId}")!.Status);
        Assert.Equal(404, e.Http($"/Share/Data/UserFileMaps/{shareId}")!.Status);
        Assert.Equal(404, e.Http(ClientPath.Share(UserFileType.UserFileMap, shareId + 1, false))!.Status);

        // Shadow/{Data|Preview}/{type}/{shadowId} (no shadow previews offline).
        var shadow = new ProtoReaderFields(Ok(e.Ugc.AddShadowFile(Call("AddShadowFile", w => { w.VarintField(1, 3); w.VarintField(2, mi); })),
            "AddShadowFileResponse")).V(2);
        Assert.Equal(map, e.Http(ClientPath.Shadow(UserFileType.UserFileMap, shadow, false))!.Body);
        Assert.Equal(map, e.Http($"/Shadow/Data/UserFile_Map/{shadow}")!.Body);
        Assert.Equal(404, e.Http(ClientPath.Shadow(UserFileType.UserFileMap, shadow, true))!.Status);
        Assert.Equal(404, e.Http($"/Shadow/Data/UserFileUnknown/{shadow}")!.Status);

        // Show/UserFileUserIcon/{avatarId} (PrepareUserIconCache passes type 5).
        var icon = Gzip("synthetic icon"u8.ToArray());
        Assert.Equal(1u, e.Add(5, icon).Index);
        Assert.Equal("08011001", Hex(e.Profile.SetUserIcon(new ApiCall("ugc", "SetUserIcon", "", "", Unhex("08ffffffffffffffffff01"))).Response));
        Assert.Equal(icon, e.Http(ClientPath.Show(UserFileType.UserFileUserIcon, e.Me))!.Body);
        Assert.Equal(icon, e.Http($"/Show/UserFile_UserIcon/{e.Me}")!.Body);
        Assert.Equal(404, e.Http(ClientPath.Show(UserFileType.UserFileWeapon, e.Me))!.Status);

        // Show/UserFileGuildIcon/{guildId} (PrepareGuildIconCache passes type 6): the player's own guild with custom icon 1.
        var guildIcon = Gzip("synthetic guild icon"u8.ToArray());
        Assert.Equal(1u, e.Add(6, guildIcon).Index);
        ulong guildId = GuildIdOf(e.Me);
        Assert.Equal(404, e.Http(ClientPath.Show(UserFileType.UserFileGuildIcon, guildId))!.Status);   // no guild yet
        e.K.Edit(a => a.Online.Guild = new Cnr.Services.Online.Guild.GuildState { GuildId = guildId, Name = "Synthetic", IconId = -1 });
        Assert.Equal(guildIcon, e.Http(ClientPath.Show(UserFileType.UserFileGuildIcon, guildId))!.Body);
        Assert.Equal(guildIcon, e.Http($"/Show/UserFile_GuildIcon/{guildId}")!.Body);
        Assert.Equal(404, e.Http(ClientPath.Show(UserFileType.UserFileUserIcon, guildId))!.Status);
    }

    // ---- bytes-storage -------------------------------------------------------------------------------------------------

    private static ApiCall Bs(string method, Action<ProtoWriter> body)
    {
        var w = new ProtoWriter();
        body(w);
        return new ApiCall("bytes-storage", method, "", method + "Request", w.ToArray());
    }

    [Fact]
    public void Palette_contents_always_answer_with_a_detail_and_are_served_back()
    {
        var e = new Env();
        var swatch = Gzip("swatch colours"u8.ToArray());
        var resp = Ok(e.Storage.CreateContent(Bs("CreateContent", w => { w.LenField(1, "palette"u8.ToArray()); w.LenField(2, swatch); })), "CreateContentResponse");
        string sha = Convert.ToHexString(SHA1.HashData(swatch)).ToLowerInvariant();
        var d = new ProtoWriter();
        d.VarintField(1, 1); d.VarintField(2, (ulong)OnlineKit.T0); d.VarintField(3, (ulong)OnlineKit.T0);
        d.LenField(4, Encoding.ASCII.GetBytes(sha)); d.VarintField(5, (ulong)swatch.Length);
        var expect = new ProtoWriter(); expect.VarintField(1, 1); expect.LenField(2, d.ToArray());
        Assert.Equal(Hex(expect.ToArray()), Hex(resp));
        Assert.Equal(swatch, e.Http($"/palette/content/palette_{sha}")!.Body);
        var summary = e.Http($"/palette/summary/{e.Me}")!;
        Assert.Equal(200, summary.Status);
        Assert.Equal(1ul, new ProtoReaderFields(summary.Body).V(1));        // counter
        // Modify an absent index: NoSuchIndex (3); delete: Success, the content goes.
        Assert.Equal("0803", Hex(Ok(e.Storage.ModifyContent(Bs("ModifyContent", w => { w.LenField(1, "palette"u8.ToArray()); w.VarintField(2, 9); w.LenField(3, [1]); })), "ModifyContentResponse")));
        Assert.Equal("0801", Hex(Ok(e.Storage.DeleteContent(Bs("DeleteContent", w => { w.LenField(1, "palette"u8.ToArray()); w.VarintField(2, 1); })), "DeleteContentResponse")));
        Assert.Equal(404, e.Http($"/palette/content/palette_{sha}")!.Status);
        Assert.Equal(404, e.Http($"/palette/summary/{e.Me}")!.Status);
        // A key that would leave the tree is refused (NoSuchKey).
        Assert.Equal("0802", Hex(Ok(e.Storage.CreateContent(Bs("CreateContent", w => { w.LenField(1, ".."u8.ToArray()); w.LenField(2, [1]); })), "CreateContentResponse")));
    }

    [Fact]
    public void Bytes_storage_refuses_new_keys_past_the_key_cap()
    {
        var e = new Env();
        ApiCall Create(string key) => Bs("CreateContent", w => { w.LenField(1, Encoding.ASCII.GetBytes(key)); w.LenField(2, [1, 2]); });
        for (int i = 0; i < BytesStorageApi.MaxKeys; i++)
            Assert.StartsWith("0801", Hex(Ok(e.Storage.CreateContent(Create($"key{i}")), "CreateContentResponse")));
        // A new key past the cap: OutOfLimit (4), nothing stored; an existing key still takes contents.
        Assert.Equal("0804", Hex(Ok(e.Storage.CreateContent(Create("onemore")), "CreateContentResponse")));
        Assert.Equal(BytesStorageApi.MaxKeys, e.K.Acc.Online.Ugc.Keys.Count);
        Assert.StartsWith("0801", Hex(Ok(e.Storage.CreateContent(Create("key0")), "CreateContentResponse")));
    }

    [Fact]
    public void Homeland_layout_files_round_trip_through_Put_and_the_STORAGE_GETs()
    {
        var e = new Env();
        var layout = new byte[] { 1, 2, 3, 4 };
        var resp = Ok(e.Storage.PutContent(Bs("PutContent", w => { w.LenField(1, "homeland/space.bytes"u8.ToArray()); w.LenField(2, layout); })), "PutContentResponse");
        Assert.StartsWith("0801", Hex(resp));
        Assert.Contains(FieldChunks.Split(resp).Items, c => c.Field == 2);
        Assert.Equal(layout, e.Http($"/content/{e.Me}/homeland_space.bytes")!.Body);
        Assert.Equal(200, e.Http($"/summary/{e.Me}")!.Status);
        Assert.Equal("0801", Hex(Ok(e.Storage.DelContent(Bs("DelContent", w => w.LenField(1, "homeland/space.bytes"u8.ToArray()))), "DelContentResponse")));
        Assert.Equal(404, e.Http($"/content/{e.Me}/homeland_space.bytes")!.Status);
        Assert.Equal("0802", Hex(Ok(e.Storage.GetCheckResult(Bs("GetCheckResult", _ => { })), "GetCheckResultResponse")));  // Passed
    }

    // ---- GET routing in the game server --------------------------------------------------------------------------------

    [Fact]
    public async Task The_game_server_registers_ugc_and_bytes_storage_and_routes_their_GETs()
    {
        var dir = TestData.TempDir();
        await using var g = new GameServer(new ServerSettings { DataDir = dir });
        Assert.Contains("ugc/AddUserFile", g.Api.Registered);
        Assert.Contains("ugc/CopyShareFile", g.Api.Registered);
        Assert.Contains("bytes-storage/CreateContent", g.Api.Registered);
        var acc = g.Accounts.ForWorld("tester");
        g.Accounts.Mutate(acc.AccountId, a => a.UgcLimits[1] = 10);
        var content = Gzip("weapon"u8.ToArray());
        var add = new ProtoWriter(); add.VarintField(1, 1); add.LenField(2, content);
        Assert.Equal(ApiErrorCode.Success, g.Api.Dispatch(new ApiCall("ugc", "AddUserFile", acc.Token, "", add.ToArray())).Code);
        HttpResponse Get(string p) => g.Handle(new HttpRequest { Method = "GET", Path = p, Headers = new() }).Result;
        Assert.Equal(content, Get($"/User/{AccountRng.Secret(acc.AvatarId)}/{acc.AvatarId}/UserFileWeapon/1").Body);
        Assert.Equal(404, Get($"/User//{acc.AvatarId}/UserFileWeapon/..").Status);
        Assert.Equal(404, Get("/../summary/1").Status);
        Assert.Equal(404, Get("/something/else").Status);
        Assert.Equal(404, Get($"/Show/UserFileGuildIcon/{GuildIdOf(acc.AvatarId)}").Status);
    }

    private static ulong GuildIdOf(ulong avatarId) => Cnr.Services.Online.Guild.GuildRules.OwnBase + avatarId;

    // ---- small readers -------------------------------------------------------------------------------------------------

    /// <summary>The last varint / string of each field of a message.</summary>
    private sealed class ProtoReaderFields(byte[] msg)
    {
        private readonly List<(int Field, int Wire, ulong Varint, byte[] Bytes)> _f = CommonCodec.ReadFields(msg);
        public ulong V(int field) => _f.LastOrDefault(x => x.Field == field && x.Wire == 0).Varint;
        public string S(int field) => _f.Where(x => x.Field == field && x.Wire == 2).Select(x => Encoding.UTF8.GetString(x.Bytes)).LastOrDefault() ?? "";
    }

    private sealed class KbeWriterHelper
    {
        private readonly KbeWriter _w = new();
        public KbeWriterHelper I32(int v) { _w.I32(v); return this; }
        public KbeWriterHelper U32(uint v) { _w.U32(v); return this; }
        public byte[] Bytes => _w.ToArray();
    }
}
