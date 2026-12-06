// CNR warehouse/inventory diagnostic probe.
//
// Purpose: find why the warehouse/backpack shows no owned weapons even though the shop
// correctly marks them OWNED. It hooks the exact chain the warehouse uses and prints what
// each step returns when you open the warehouse.
//
// Run (rooted device, frida-server running):
//   frida -U -n com.joydo.minestrikenew -l cnr_inventory_probe.js     (attach to the running game)
// or spawn:
//   frida -U -f com.joydo.minestrikenew -l cnr_inventory_probe.js
// Then: get to home, OPEN THE WAREHOUSE/BACKPACK, and copy the [cnr] lines it prints.
//
// All offsets are libil2cpp.so RVAs (same ones the loader patches), added to the live base.

var RVA = {
  InitWeaponDataList:               0x347EA30, // builds the warehouse weapon catalog
  GetWarehouseWeaponNameListWithType:0x347E2C4, // returns the List<string> the warehouse shows, per type
  GetWeaponExtraData:               0x33CD404, // static: (uint id, bool) -> WeaponExtraData or null  [ownership]
  get_IsEnabled:                    0x388A128, // WeaponDatas.get_IsEnabled() -> bool                 [visible?]
  GetAllSystemWeaponProps:          0x4264904, // the config source the catalog iterates (shop uses it too)
};

var n = {}; // per-hook log caps so we don't flood

function cap(key, max) { n[key] = (n[key] || 0) + 1; return n[key] <= max; }

function hook(name, rva, onEnter, onLeave) {
  var base = Module.findBaseAddress('libil2cpp.so');
  try {
    Interceptor.attach(base.add(rva), { onEnter: onEnter || function(){}, onLeave: onLeave || function(){} });
    console.log('[cnr] hooked ' + name + ' @ ' + base.add(rva));
  } catch (e) { console.log('[cnr] FAILED to hook ' + name + ': ' + e); }
}

function listCount(ptr) { // il2cpp List<T>: _items @0x10, _size @0x18
  try { return (ptr.isNull()) ? -1 : ptr.add(0x18).readS32(); } catch (e) { return -2; }
}

function install() {
  var base = Module.findBaseAddress('libil2cpp.so');
  if (!base) { setTimeout(install, 500); return; }
  console.log('[cnr] libil2cpp base = ' + base + ' — installing hooks; open the warehouse after home loads');

  hook('GetAllSystemWeaponProps', RVA.GetAllSystemWeaponProps, null, function (r) {
    if (cap('props', 3)) console.log('[cnr] GetAllSystemWeaponProps -> count=' + listCount(r) + ' (config source; should be ~615)');
  });

  hook('InitWeaponDataList', RVA.InitWeaponDataList, function () {
    console.log('[cnr] >>> InitWeaponDataList ENTER (catalog build)');
  }, function () {
    console.log('[cnr] <<< InitWeaponDataList LEAVE (if you do not see this, it threw mid-build)');
  });

  hook('GetWeaponExtraData', RVA.GetWeaponExtraData, function (a) {
    this.id = a[0].toInt32();
  }, function (r) {
    if (cap('ge', 80)) console.log('[cnr] GetWeaponExtraData(id=' + this.id + ') -> ' + (r.isNull() ? 'NULL (not owned)' : 'OWNED'));
  });

  hook('get_IsEnabled', RVA.get_IsEnabled, null, function (r) {
    if (cap('en', 80)) console.log('[cnr] WeaponDatas.get_IsEnabled -> ' + r.toInt32());
  });

  hook('GetWarehouseWeaponNameListWithType', RVA.GetWarehouseWeaponNameListWithType, function (a) {
    // may be static (a0=type) or instance (a0=this,a1=type); print both low ints
    this.a0 = a[0]; this.a1 = a[1];
  }, function (r) {
    console.log('[cnr] *** GetWarehouseWeaponNameListWithType -> list count=' + listCount(r) +
                '  (THIS is what the warehouse shows for one weapon type; 0 across all types = empty warehouse)');
  });

  console.log('[cnr] hooks installed.');
}
install();
