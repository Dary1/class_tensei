"""Test fixture (REQ-0014): turn a VRM 1.0 file into a VRM 0.x file, to exercise UniVRM's 0.x migration path without
downloading anything. Only use it on models whose licence allows modification (e.g. the VRM Consortium sample
"Seed-san", modification: allowModificationRedistribution); the output is a local test file, never committed.

    python tools/avatars/make_vrm0_fixture.py <in VRM 1.0> <out VRM 0.x>

VRM 0.x faces -Z in glTF space (1.0 faces +Z): geometry, node transforms and inverse bind matrices are rotated 180°
about Y. VRMC_* extensions are replaced by the 0.x `VRM` extension (meta, humanoid, first person, blend shapes from
the 1.0 morph-target expressions, empty secondary animation, glTF materials)."""
import json, struct, sys

R = (-1.0, 1.0, -1.0)
THUMB = {'ThumbMetacarpal': 'ThumbProximal', 'ThumbProximal': 'ThumbIntermediate'}
COMP = {'SCALAR': 1, 'VEC2': 2, 'VEC3': 3, 'VEC4': 4, 'MAT4': 16}


def read(path):
    b = open(path, 'rb').read()
    assert b[:4] == b'glTF'
    jl = struct.unpack_from('<I', b, 12)[0]
    j = json.loads(b[20:20 + jl])
    bl = struct.unpack_from('<I', b, 20 + jl)[0]
    return j, bytearray(b[28 + jl:28 + jl + bl])


def write(path, j, bin_):
    js = json.dumps(j, ensure_ascii=False, separators=(',', ':')).encode()
    js += b' ' * ((4 - len(js) % 4) % 4)
    bin_ = bytes(bin_) + b'\0' * ((4 - len(bin_) % 4) % 4)
    total = 12 + 8 + len(js) + 8 + len(bin_)
    with open(path, 'wb') as f:
        f.write(b'glTF' + struct.pack('<II', 2, total) + struct.pack('<I', len(js)) + b'JSON' + js + struct.pack('<I', len(bin_)) + b'BIN\0' + bin_)


def flip_accessor(j, bin_, ai, kind, done):
    if ai is None or (ai, kind) in done:
        return
    done.add((ai, kind))
    a = j['accessors'][ai]
    assert a['componentType'] == 5126, 'float accessor expected'
    n = COMP[a['type']]

    def flip_view(view_index, offset, count, stride_default):
        bv = j['bufferViews'][view_index]
        base = bv.get('byteOffset', 0) + offset
        stride = bv.get('byteStride', stride_default)
        for i in range(count):
            p = base + i * stride
            v = list(struct.unpack_from('<%df' % n, bin_, p))
            if kind == 'mat4':
                r4 = (-1.0, 1.0, -1.0, 1.0)
                v = [v[c * 4 + r] * r4[r] * r4[c] for c in range(4) for r in range(4)]
            else:
                v[0] = -v[0]; v[2] = -v[2]
            struct.pack_into('<%df' % n, bin_, p, *v)

    if 'bufferView' in a:
        flip_view(a['bufferView'], a.get('byteOffset', 0), a['count'], 4 * n)
    if 'sparse' in a:
        s = a['sparse']
        flip_view(s['values']['bufferView'], s['values'].get('byteOffset', 0), s['count'], 4 * n)
    if kind != 'mat4' and 'min' in a and 'max' in a:
        mn, mx = a['min'], a['max']
        a['min'] = [-mx[0], mn[1], -mx[2]] + mn[3:]
        a['max'] = [-mn[0], mx[1], -mn[2]] + mx[3:]


def main(src, dst):
    j, bin_ = read(src)
    v1 = j['extensions']['VRMC_vrm']
    done = set()
    for m in j.get('meshes', []):
        for p in m['primitives']:
            at = p['attributes']
            flip_accessor(j, bin_, at.get('POSITION'), 'vec', done)
            flip_accessor(j, bin_, at.get('NORMAL'), 'vec', done)
            flip_accessor(j, bin_, at.get('TANGENT'), 'vec', done)
            for t in p.get('targets', []):
                flip_accessor(j, bin_, t.get('POSITION'), 'vec', done)
                flip_accessor(j, bin_, t.get('NORMAL'), 'vec', done)
                flip_accessor(j, bin_, t.get('TANGENT'), 'vec', done)
    for s in j.get('skins', []):
        flip_accessor(j, bin_, s.get('inverseBindMatrices'), 'mat4', done)
    for n in j['nodes']:
        if 'translation' in n:
            t = n['translation']; n['translation'] = [-t[0], t[1], -t[2]]
        if 'rotation' in n:
            q = n['rotation']; n['rotation'] = [-q[0], q[1], -q[2], q[3]]
        if 'matrix' in n:
            raise SystemExit('node matrices are not supported by this fixture tool')
    # extensions
    for k in [k for k in j['extensions'] if k.startswith('VRMC_')]:
        del j['extensions'][k]
    j['extensionsUsed'] = [e for e in j.get('extensionsUsed', []) if not e.startswith('VRMC_')] + ['VRM']
    for m in j.get('materials', []):
        m.get('extensions', {}).pop('VRMC_materials_mtoon', None)
    meta1 = v1['meta']
    thumb = -1
    for ti, t in enumerate(j.get('textures', [])):
        if t.get('source') == meta1.get('thumbnailImage'):
            thumb = ti
    bones = []
    for name, b in v1['humanoid']['humanBones'].items():
        for k, v in THUMB.items():
            if name.endswith(k):
                name = name[:-len(k)] + v
                break
        bones.append({'bone': name, 'node': b['node'], 'useDefaultValues': True})
    head = v1['humanoid']['humanBones']['head']['node']
    node_mesh = {i: n['mesh'] for i, n in enumerate(j['nodes']) if 'mesh' in n}
    groups = []
    for preset, e in (v1.get('expressions', {}).get('preset', {}) or {}).items():
        binds = [{'mesh': node_mesh[b['node']], 'index': b['index'], 'weight': 100.0 * b['weight']}
                 for b in e.get('morphTargetBinds', []) if b['node'] in node_mesh]
        groups.append({'name': preset, 'presetName': preset.lower() if preset not in ('aa', 'ih', 'ou', 'ee', 'oh') else {'aa': 'a', 'ih': 'i', 'ou': 'u', 'ee': 'e', 'oh': 'o'}[preset],
                       'binds': binds, 'materialValues': [], 'isBinary': bool(e.get('isBinary', False))})
    curve = {'curve': [0, 0, 0, 1, 1, 1, 1, 0], 'xRange': 90, 'yRange': 10}
    j['extensions']['VRM'] = {
        'exporterVersion': 'tensei-vrm0-fixture', 'specVersion': '0.0',
        'meta': {'title': (meta1.get('name') or '') + ' (0.x fixture)', 'version': meta1.get('version', ''),
                 'author': ', '.join(meta1.get('authors', [])), 'contactInformation': meta1.get('contactInformation', ''),
                 'reference': '', 'texture': thumb, 'allowedUserName': 'Everyone', 'violentUssageName': 'Allow',
                 'sexualUssageName': 'Allow', 'commercialUssageName': 'Allow', 'otherPermissionUrl': '',
                 'licenseName': 'Other', 'otherLicenseUrl': meta1.get('licenseUrl', '')},
        'humanoid': {'humanBones': bones, 'armStretch': 0.05, 'legStretch': 0.05, 'upperArmTwist': 0.5, 'lowerArmTwist': 0.5,
                     'upperLegTwist': 0.5, 'lowerLegTwist': 0.5, 'feetSpacing': 0, 'hasTranslationDoF': False},
        'firstPerson': {'firstPersonBone': head, 'firstPersonBoneOffset': {'x': 0, 'y': 0.06, 'z': 0}, 'meshAnnotations': [],
                        'lookAtTypeName': 'Bone', 'lookAtHorizontalInner': curve, 'lookAtHorizontalOuter': curve,
                        'lookAtVerticalDown': curve, 'lookAtVerticalUp': curve},
        'blendShapeMaster': {'blendShapeGroups': groups},
        'secondaryAnimation': {'boneGroups': [], 'colliderGroups': []},
        'materialProperties': [{'name': m.get('name', ''), 'shader': 'VRM_USE_GLTFSHADER', 'renderQueue': -1, 'floatProperties': {},
                                'vectorProperties': {}, 'textureProperties': {}, 'keywordMap': {}, 'tagMap': {}} for m in j.get('materials', [])],
    }
    write(dst, j, bin_)
    print(f'wrote {dst}: {len(bones)} bones, {len(groups)} blend shape groups, {len(done)} accessors flipped')


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2])
