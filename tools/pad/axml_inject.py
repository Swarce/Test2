#!/usr/bin/env python3
# Surgical injector: add one <meta-data android:name=NAME android:value=VALUE/> under <application>
# to a binary AndroidManifest.xml, changing only the string pool (append 2 strings) and inserting a
# cloned START/END element pair. Everything else stays byte-identical. Reuses existing "name"/"value"
# attribute-name string indices so framework resource IDs (resource map) are preserved by construction.
import struct, sys

RES_XML=0x0003; RES_STRPOOL=0x0001; RES_RESMAP=0x0180
RES_START_NS=0x0100; RES_END_NS=0x0101; RES_START_EL=0x0102; RES_END_EL=0x0103
UTF8_FLAG=1<<8

def u16(b,o): return struct.unpack_from('<H',b,o)[0]
def u32(b,o): return struct.unpack_from('<I',b,o)[0]

class Pool:
    def __init__(s,data,off):
        s.off=off
        s.type=u16(data,off); s.hdr=u16(data,off+2); s.size=u32(data,off+4)
        s.scount=u32(data,off+8); s.stycount=u32(data,off+12); s.flags=u32(data,off+16)
        s.strstart=u32(data,off+20); s.stystart=u32(data,off+24)
        s.utf8=bool(s.flags & UTF8_FLAG)
        s.offs=[u32(data,off+28+4*i) for i in range(s.scount)]
        s.data=data[off:off+s.size]
        s.strings=[]
        base=s.strstart
        for i in range(s.scount):
            p=off+base+s.offs[i]
            s.strings.append(s._decode(data,p))
    def _decode(s,data,p):
        if s.utf8:
            # u8 char-len (maybe 2 bytes if high bit), u8 byte-len (maybe 2), bytes, null
            n=data[p]; q=p+1
            if n&0x80: n=((n&0x7f)<<8)|data[q]; q+=1
            bl=data[q]; q+=1
            if bl&0x80: bl=((bl&0x7f)<<8)|data[q]; q+=1
            return data[q:q+bl].decode('utf-8')
        else:
            n=u16(data,p); q=p+2
            if n&0x8000: n=((n&0x7fff)<<16)|u16(data,q); q+=2
            return data[q:q+n*2].decode('utf-16-le')
    def index(s,string):
        return s.strings.index(string) if string in s.strings else -1

def enc_str(string, utf8):
    if utf8:
        b=string.encode('utf-8'); n=len(string)
        assert n<0x80 and len(b)<0x80
        return bytes([n,len(b)])+b+b'\x00'
    else:
        u=string.encode('utf-16-le'); n=len(string)
        assert n<0x8000
        return struct.pack('<H',n)+u+b'\x00\x00'

def inject(raw, name, value):
    assert u16(raw,0)==RES_XML
    total=u32(raw,4)
    # locate chunks
    pool=Pool(raw, 8)
    # find START element for 'application' and the attribute name indices for 'name','value' and the
    # 'meta-data' element-name index, plus the android namespace uri index. Also grab a template meta-data.
    idx_meta=pool.index('meta-data'); idx_name=pool.index('name'); idx_value=pool.index('value')
    assert idx_meta>=0 and idx_name>=0 and idx_value>=0, (idx_meta,idx_name,idx_value)
    # walk chunks after pool to find a template meta-data START_EL and the application START_EL offset
    o=8+pool.size
    app_start_end=None   # file offset just AFTER the application START_EL chunk
    tmpl=None            # (start,end) slice of a meta-data START_EL chunk
    ns_uri=None
    while o < total:
        ctype=u16(raw,o); csize=u32(raw,o+4)
        if ctype==RES_START_NS and ns_uri is None:
            ns_uri=u32(raw,o+20)  # uri stridx
        if ctype==RES_START_EL:
            name_idx=u32(raw,o+20)
            if name_idx==pool.index('application') and app_start_end is None:
                app_start_end=o+csize
            if name_idx==idx_meta and tmpl is None:
                # ensure it's a 2-attr meta-data with string value to clone cleanly
                attrcount=u16(raw,o+28)
                tmpl=(o,o+csize,attrcount)
        o+=csize
    assert app_start_end is not None, "no <application> START"
    assert tmpl is not None, "no template meta-data"
    ts,te,tac=tmpl
    tchunk=bytearray(raw[ts:te])
    # New string indices (appended at end of pool, beyond resource-map range => safe as values)
    new_name_idx=pool.scount
    new_val_idx=pool.scount+1
    # START_EL layout: ResXMLTree_node = header(8) + lineNumber(4) + comment(4) = 16 bytes, THEN
    # attrExt = ns(4) name(4) attributeStart(u16) attributeSize(u16) attributeCount(u16) id/class/style(u16*3).
    # So element name_idx @ chunk+20, attributeStart @ chunk+24; attributes begin at chunk+16+attributeStart.
    # Each attribute (20 bytes): ns(4) name(4) rawValue(4) typedSize(u16) res0(u8) dataType(u8) data(4).
    el_ns=u32(tchunk,16)                 # element namespace (meta-data has none: 0xFFFFFFFF)
    attrStart=u16(tchunk,24)
    attrCount=u16(tchunk,28)
    attr0=16+attrStart
    ATTR=20
    assert attrCount==2, ("template meta-data attrCount!=2", attrCount)
    # The template is itself a <meta-data android:name=.. android:value=..>, so attr0 is already android:name
    # and attr1 android:value (keep their ns + name indices). Only repoint each VALUE to our new strings.
    def set_value(ci, val_stridx):
        base=attr0+ci*ATTR
        struct.pack_into('<I',tchunk,base+8,val_stridx)   # rawValue = string index
        struct.pack_into('<H',tchunk,base+12,8)           # typed size = 8
        tchunk[base+14]=0                                 # res0
        tchunk[base+15]=0x03                              # dataType = TYPE_STRING
        struct.pack_into('<I',tchunk,base+16,val_stridx)  # typed data = string index
    # make sure attr0 is 'name' and attr1 is 'value' (standard order); swap target if reversed
    a0name=u32(tchunk,attr0+4);
    if a0name==idx_name:
        set_value(0,new_name_idx); set_value(1,new_val_idx)
    else:
        set_value(0,new_val_idx); set_value(1,new_name_idx)
    newstart=bytes(tchunk)
    line=u32(newstart,8)
    # Matching END_EL (type 0x0103, size 24): header(8)+lineNumber(4)+comment(4=-1)+ns(4)+name(4)
    end=struct.pack('<HHIIIII',RES_END_EL,16,24,line,0xFFFFFFFF,el_ns,idx_meta)
    inserted=newstart+end
    # --- rebuild string pool: append 2 strings ---
    add1=enc_str(name, pool.utf8); add2=enc_str(value, pool.utf8)
    newstrings=add1+add2
    # new offsets array has scount+2 entries; data shifts by +8 (two u32 offsets)
    old_off_region=28+4*pool.scount
    # string data currently starts at pool.off+pool.strstart; new offsets add 8 bytes
    add_strpool=8+len(newstrings)
    # pad whole pool to 4
    # recompute: the two new strings sit at end of existing string data
    old_data_len=pool.size-pool.strstart   # bytes of string (and style) data
    new_last_offset=old_data_len           # offset of first new string = end of current data (styles assumed 0)
    newoffs=list(pool.offs)+[new_last_offset, new_last_offset+len(add1)]
    # all existing offsets unchanged (data region only grows at the end)
    pool_body=bytearray()
    pool_body+=struct.pack('<IIIII', pool.scount+2, pool.stycount, pool.flags, pool.strstart+8, (pool.stystart+8 if pool.stystart else 0))
    for off in newoffs: pool_body+=struct.pack('<I',off)
    # existing string/style data:
    existing_data=pool.data[pool.strstart:]
    pool_body+=existing_data+newstrings
    # pad to 4
    while (8+len(pool_body))%4: pool_body+=b'\x00'
    new_pool=struct.pack('<HHI',RES_STRPOOL,28,8+len(pool_body))+pool_body
    # --- assemble new file ---
    before_pool=raw[:8]
    after_pool_to_app=raw[8+pool.size:app_start_end]
    after_app=raw[app_start_end:]
    body=new_pool+after_pool_to_app+inserted+after_app
    newtotal=8+len(body)
    out=struct.pack('<HHI',RES_XML,8,newtotal)+body
    return out

if __name__=='__main__':
    raw=open(sys.argv[1],'rb').read()
    out=inject(raw, sys.argv[3], sys.argv[4])
    open(sys.argv[2],'wb').write(out)
    print("wrote",sys.argv[2],"orig",len(raw),"new",len(out),"delta",len(out)-len(raw))
