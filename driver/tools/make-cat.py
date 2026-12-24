#!/usr/bin/env python3
"""Genera y firma un catalogo (.cat) v2 de paquete de driver.

Catalogo version 2: cada archivo lleva DOS entradas de miembro,
SHA-256 y SHA-1 (replicadas, como hace MakeCat con
CatalogVersion=2/HashAlgorithms=SHA256). La primera version de este
generador solo emitia SHA-256 y Windows 10 19045 lo rechazo al
instalar: "Driver package INF file hash is not present in catalog
file" (0xE000024B) y ERROR 577 al cargar, porque la busqueda del
hash del paquete se hace tambien/en contexto SHA-1.

Implementacion original a partir de la estructura publica del formato
de catalogo de Microsoft (PKCS#7 SignedData con contenido
1.3.6.1.4.1.311.10.1 "CatalogList"), contrastada campo a campo contra
un catalogo oficial de los kits WDK (delta.cat, firmado por
Microsoft): misma cabecera CatalogList, mismos atributos de miembro
(File, GUID de tipo de sujeto, SpcIndirectDataContent) y mismo
atributo de catalogo OSAttr, cambiando SHA-1 por SHA-256 y omitiendo
los page hashes de PE (opcionales; makecat tampoco los genera).

Esto existe porque Inf2Cat/makecat son binarios Windows y el
toolchain cruzado corre en Linux. El catalogo resultante esta
validado estructuralmente (ver modo verify) pero NO probado en
Windows hasta la primera instalacion real: si Windows lo rechaza,
la guia docs/FASE3-DRIVER-V0.md documenta el plan B.

Uso:
  make-cat.py create [--chain raiz.pem] salida.cat cert.pem clave.pem archivo1 [...]
  make-cat.py verify catalogo.cat cert.pem archivo1 [archivo2...]

Hash de miembro: para PE (.sys/.exe/.dll) el hash Authenticode
SHA-256 (excluye checksum, entrada del certificado y la tabla de
certificados); para el resto (p. ej. .inf) SHA-256 de los bytes.
La clave privada nunca debe salir de la maquina que firma ni
incluirse en el paquete entregado.
"""
import datetime
import hashlib
import os
import struct
import subprocess
import sys
import tempfile

# ---------- DER minimo ----------
def der_len(n):
    if n < 0x80:
        return bytes([n])
    b = n.to_bytes((n.bit_length() + 7) // 8, 'big')
    return bytes([0x80 | len(b)]) + b

def tlv(tag, content):
    return bytes([tag]) + der_len(len(content)) + content

def seq(*parts):
    return tlv(0x30, b''.join(parts))

def setof(parts):
    return tlv(0x31, b''.join(sorted(parts)))

def oid(arcs):
    out = [40 * arcs[0] + arcs[1]]
    for a in arcs[2:]:
        chunk = [a & 0x7f]
        a >>= 7
        while a:
            chunk.append(0x80 | (a & 0x7f))
            a >>= 7
        out.extend(reversed(chunk))
    return tlv(0x06, bytes(out))

def integer(n):
    b = n.to_bytes(max(1, (n.bit_length() + 7) // 8), 'big')
    if b[0] & 0x80:
        b = b'\x00' + b
    return tlv(0x02, b)

def octet(b):
    return tlv(0x04, b)

def bmp(s):
    return tlv(0x1e, s.encode('utf-16-be'))

def explicit(n, content):
    return tlv(0xa0 + n, content)

NULL = b'\x05\x00'
OID_SHA256 = oid([2, 16, 840, 1, 101, 3, 4, 2, 1])
OID_SHA1 = oid([1, 3, 14, 3, 2, 26])
HASH_ALGS = {'sha256': OID_SHA256, 'sha1': OID_SHA1}
OID_RSA = oid([1, 2, 840, 113549, 1, 1, 1])
OID_SIGNED_DATA = oid([1, 2, 840, 113549, 1, 7, 2])
OID_CATALOG_LIST = oid([1, 3, 6, 1, 4, 1, 311, 10, 1])
OID_CAT_HEADER_1 = oid([1, 3, 6, 1, 4, 1, 311, 12, 1, 1])
OID_CAT_HEADER_2 = oid([1, 3, 6, 1, 4, 1, 311, 12, 1, 2])
OID_CAT_NAME_VALUE = oid([1, 3, 6, 1, 4, 1, 311, 12, 2, 1])
OID_CAT_MEMBER_INFO = oid([1, 3, 6, 1, 4, 1, 311, 12, 2, 2])
OID_SPC_INDIRECT = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 4])
OID_SPC_PE_IMAGE = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 15])
OID_SPC_GENERIC = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 25])
OID_CONTENT_TYPE = oid([1, 2, 840, 113549, 1, 9, 3])
OID_MESSAGE_DIGEST = oid([1, 2, 840, 113549, 1, 9, 4])
OID_SPC_STATEMENT = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 11])
OID_INDIVIDUAL_CS = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 21])
OID_SPC_OPUS = oid([1, 3, 6, 1, 4, 1, 311, 2, 1, 12])

# GUID de tipo de sujeto observados en catalogos oficiales:
# PE y INF respectivamente.
GUID_PE = '{C689AAB8-8E78-11D0-8C47-00C04FC295EE}'
GUID_INF = '{DE351A42-8E59-11D0-8C47-00C04FC295EE}'

def alg(oid_der):
    return seq(oid_der, NULL)

# ---------- lectura DER (verify / certificado) ----------
def read_tlv(data, off):
    tag = data[off]
    off += 1
    if tag & 0x1f == 0x1f:
        raise ValueError('multi-byte tag unsupported')
    first = data[off]
    off += 1
    if first & 0x80:
        n = first & 0x7f
        length = int.from_bytes(data[off:off + n], 'big')
        off += n
    else:
        length = first
    return tag, off, length, off + length

def children(data, start, end):
    out, off = [], start
    while off < end:
        tag, cs, _ln, ce = read_tlv(data, off)
        out.append((tag, off, cs, ce))
        off = ce
    return out

def pem_to_der(path):
    import base64
    txt = open(path).read()
    body = ''.join(l.strip() for l in txt.splitlines()
                   if l and not l.startswith('-----'))
    return base64.b64decode(body)

def cert_issuer_serial(cert_der):
    _t, cs, _l, ce = read_tlv(cert_der, 0)
    tbs = children(cert_der, cs, ce)[0]
    parts = children(cert_der, tbs[2], tbs[3])
    i = 1 if parts[0][0] == 0xa0 else 0
    serial = cert_der[parts[i][1]:parts[i][3]]
    issuer = cert_der[parts[i + 2][1]:parts[i + 2][3]]
    return issuer, serial

# ---------- hash de miembro ----------
def pe_authenticode_hash(data, alg_name='sha256'):
    if data[:2] != b'MZ':
        raise ValueError('not a PE file')
    pe_off = struct.unpack_from('<I', data, 0x3c)[0]
    if data[pe_off:pe_off + 4] != b'PE\0\0':
        raise ValueError('no PE signature')
    coff = pe_off + 4
    nsections = struct.unpack_from('<H', data, coff + 2)[0]
    opt_size = struct.unpack_from('<H', data, coff + 16)[0]
    opt = coff + 20
    magic = struct.unpack_from('<H', data, opt)[0]
    if magic == 0x20b:
        dirs_off = opt + 112
    elif magic == 0x10b:
        dirs_off = opt + 96
    else:
        raise ValueError('unknown optional header magic')
    checksum_off = opt + 64
    cert_entry_off = dirs_off + 4 * 8
    _cert_addr, cert_size = struct.unpack_from('<II', data, cert_entry_off)
    # OJO (correccion 2026-12-24, HashMismatch/0x80096002 en Windows):
    # la cabecera se hashea hasta SizeOfHeaders (campo del optional
    # header, 1024 en ohfilter.sys), no hasta el fin de la tabla de
    # secciones (624); el relleno entre ambos entra en el hash, y el
    # contador SUM_OF_BYTES_HASHED arranca en SizeOfHeaders. Con el
    # fin de tabla, el paso de "datos extra" re-hasheaba 400 bytes
    # duplicados de la ultima seccion y el digest no coincidia con
    # el que calcula Windows/osslsigncode.
    size_of_headers = struct.unpack_from('<I', data, opt + 60)[0]
    headers_end = max(size_of_headers, opt + opt_size + nsections * 40)
    h = hashlib.new(alg_name)
    h.update(data[:checksum_off])
    h.update(data[checksum_off + 4:cert_entry_off])
    h.update(data[cert_entry_off + 8:headers_end])
    sections = []
    for i in range(nsections):
        s = opt + opt_size + i * 40
        raw_size, raw_ptr = struct.unpack_from('<II', data, s + 16)
        if raw_size:
            sections.append((raw_ptr, raw_size))
    hashed = headers_end
    for raw_ptr, raw_size in sorted(sections):
        h.update(data[raw_ptr:raw_ptr + raw_size])
        hashed += raw_size
    file_size = len(data) - cert_size if cert_size else len(data)
    if file_size > hashed:
        h.update(data[hashed:file_size])
    return h.digest()

def member_hash(path, alg_name='sha256'):
    data = open(path, 'rb').read()
    if data[:2] == b'MZ':
        return pe_authenticode_hash(data, alg_name), True
    return hashlib.new(alg_name, data).digest(), False

# ---------- construccion ----------
def member(path, alg_name='sha256'):
    name = os.path.basename(path)
    digest, is_pe = member_hash(path, alg_name)
    reference_tag = octet((digest.hex().upper() + '\0').encode('utf-16-le'))
    guid = GUID_PE if is_pe else GUID_INF
    attr_info = seq(OID_CAT_MEMBER_INFO,
                    setof([seq(bmp(guid), integer(0x0200))]))
    attr_file = seq(OID_CAT_NAME_VALUE, setof([seq(
        bmp('File'), integer(0x010001),
        octet((name + '\0').encode('utf-16-le')))]))
    if is_pe:
        # SpcPeImageData sin page hashes, como en la firma embebida.
        obsolete = '<<<Obsolete>>>'.encode('utf-16-be')
        pe_image = seq(tlv(0x03, b'\x00\x00'),
                       explicit(0, tlv(0xa2, tlv(0x80, obsolete))))
        data_attr = seq(OID_SPC_PE_IMAGE, pe_image)
    else:
        # Valor generico tal como aparece para el .inf en delta.cat:
        # [2] { [0] vacio }.
        data_attr = seq(OID_SPC_GENERIC, tlv(0xa2, tlv(0x80, b'')))
    indirect = seq(data_attr, seq(alg(HASH_ALGS[alg_name]), octet(digest)))
    attr_indirect = seq(OID_SPC_INDIRECT, setof([indirect]))
    return seq(reference_tag, setof([attr_info, attr_file, attr_indirect])), digest

def catalog_list(paths):
    members, digests = [], []
    for p in paths:
        for alg_name in ('sha256', 'sha1'):
            m, d = member(p, alg_name)
            members.append(m)
            digests.append(d)
    # Identificador del catalogo: 16 bytes derivados de los hashes
    # de miembro (determinista; en catalogos oficiales es un GUID).
    cat_id = hashlib.sha256(b''.join(sorted(digests))).digest()[:16]
    now = datetime.datetime.now(datetime.timezone.utc)
    utctime = tlv(0x17, now.strftime('%y%m%d%H%M%SZ').encode())
    # Atributo de catalogo OSAttr: 2 = NT, 10.0 = Windows 10/11.
    osattr_inner = seq(bmp('OSAttr'), integer(0x010001),
                       octet('2:10.0\0'.encode('utf-16-le')))
    osattr = explicit(0, seq(seq(OID_CAT_NAME_VALUE, octet(osattr_inner))))
    return seq(
        seq(OID_CAT_HEADER_1),
        octet(cat_id),
        utctime,
        seq(OID_CAT_HEADER_2, NULL),
        seq(*members),
        osattr,
    )

def opus_attr(program_name='Open Hotspot'):
    # SpcSpOpusInfo ::= SEQUENCE { programName [0] SpcString OPTIONAL,
    #                              moreInfo [1] SpcLink OPTIONAL }
    # SpcString unicode: [0] IMPLICIT BMPString.
    name = tlv(0x80, program_name.encode('utf-16-be'))
    return seq(OID_SPC_OPUS, setof([seq(explicit(0, name))]))

def create(out_path, cert_pem, key_pem, paths, chain_pems=()):
    catlist = catalog_list(paths)
    cert_der = pem_to_der(cert_pem)
    attrs = [
        seq(OID_CONTENT_TYPE, setof([OID_CATALOG_LIST])),
        seq(OID_SPC_STATEMENT, setof([seq(OID_INDIVIDUAL_CS)])),
        opus_attr(),
        seq(OID_MESSAGE_DIGEST,
            setof([octet(hashlib.sha256(catlist).digest())])),
    ]
    signed_attrs_set = setof(attrs)
    signed_attrs_implicit = explicit(0, b''.join(sorted(attrs)))
    with tempfile.TemporaryDirectory() as td:
        msg, sig = os.path.join(td, 'attrs.der'), os.path.join(td, 'sig.bin')
        open(msg, 'wb').write(signed_attrs_set)
        subprocess.run(['openssl', 'dgst', '-sha256', '-sign', key_pem,
                        '-out', sig, msg], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        signature = open(sig, 'rb').read()
    issuer, serial = cert_issuer_serial(cert_der)
    signer_info = seq(integer(1), seq(issuer, serial), alg(OID_SHA256),
                      signed_attrs_implicit, alg(OID_RSA), octet(signature))
    content_info = seq(OID_CATALOG_LIST, explicit(0, catlist))
    chain_der = b''.join(pem_to_der(c) for c in chain_pems)
    signed_data = seq(integer(1), setof([alg(OID_SHA256)]), content_info,
                      explicit(0, cert_der + chain_der), setof([signer_info]))
    blob = seq(OID_SIGNED_DATA, explicit(0, signed_data))
    open(out_path, 'wb').write(blob)
    print(f'catalog: {out_path} bytes={len(blob)} members={len(paths) * 2}')
    for p in paths:
        for alg_name in ('sha256', 'sha1'):
            d, is_pe = member_hash(p, alg_name)
            print(f'  {os.path.basename(p)}'
                  f' {"PE-authenticode" if is_pe else "plain"}'
                  f' {alg_name}={d.hex()}')

def verify(cat_path, cert_pem, paths):
    data = open(cat_path, 'rb').read()
    ok = True
    _t, cs, _l, ce = read_tlv(data, 0)
    top = children(data, cs, ce)
    assert data[top[0][1]:top[0][3]] == OID_SIGNED_DATA
    _t, cs, _l, ce = read_tlv(data, top[1][2])
    sd = children(data, cs, ce)
    ci = children(data, sd[2][2], sd[2][3])
    assert data[ci[0][1]:ci[0][3]] == OID_CATALOG_LIST
    catlist_children = children(data, ci[1][2], ci[1][3])
    catlist_der = data[catlist_children[0][1]:catlist_children[0][3]]
    members_seq = children(data, catlist_children[0][2],
                           catlist_children[0][3])[4]
    member_tags = set()
    for m in children(data, members_seq[2], members_seq[3]):
        parts = children(data, m[2], m[3])
        tag = data[parts[0][2]:parts[0][3]].decode('utf-16-le').rstrip('\0')
        member_tags.add(tag)
    for p in paths:
        for alg_name in ('sha256', 'sha1'):
            d, _is_pe = member_hash(p, alg_name)
            present = d.hex().upper() in member_tags
            print(f'member {os.path.basename(p)} {alg_name} present: {present}')
            ok = ok and present
    si_set = children(data, sd[-1][2], sd[-1][3])
    si = children(data, si_set[0][2], si_set[0][3])
    attrs = children(data, si[3][2], si[3][3])
    md_ok = False
    for a in attrs:
        ap = children(data, a[2], a[3])
        if data[ap[0][1]:ap[0][3]] == OID_MESSAGE_DIGEST:
            vals = children(data, ap[1][2], ap[1][3])
            md_ok = (data[vals[0][2]:vals[0][3]]
                     == hashlib.sha256(catlist_der).digest())
    print(f'messageDigest over CatalogList match: {md_ok}')
    signed_attrs = setof([data[a[1]:a[3]] for a in attrs])
    signature = data[si[5][2]:si[5][3]]
    with tempfile.TemporaryDirectory() as td:
        msg, sig, pub = (os.path.join(td, x) for x in ('m', 's', 'p'))
        open(msg, 'wb').write(signed_attrs)
        open(sig, 'wb').write(signature)
        subprocess.run(['openssl', 'x509', '-in', cert_pem, '-pubkey',
                        '-noout', '-out', pub], check=True)
        r = subprocess.run(['openssl', 'dgst', '-sha256', '-verify', pub,
                            '-signature', sig, msg],
                           capture_output=True, text=True)
    print(f'RSA signature over attributes: {r.stdout.strip()}')
    ok = ok and md_ok and 'Verified OK' in r.stdout
    print('VERIFY', 'OK' if ok else 'FAIL')
    return 0 if ok else 1

if __name__ == '__main__':
    if sys.argv[1] == 'create':
        args, chain = sys.argv[2:], []
        while args and args[0] == '--chain':
            chain.append(args[1]); args = args[2:]
        create(args[0], args[1], args[2], args[3:], chain)
    elif sys.argv[1] == 'verify':
        sys.exit(verify(sys.argv[2], sys.argv[3], sys.argv[4:]))
    else:
        print(__doc__)
        sys.exit(2)
