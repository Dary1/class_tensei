"""Extract TMP Essential Resources from the com.unity.ugui package cache into unity/Assets/TextMesh Pro.
AssetDatabase.ImportPackage is asynchronous in -batchmode -quit, so the extraction is done here, once, and committed."""
import glob, os, sys, tarfile
root = os.path.join(os.path.dirname(__file__), '..', '..', 'unity')
pkgs = glob.glob(os.path.join(root, 'Library', 'PackageCache', 'com.unity.ugui@*', 'Package Resources', 'TMP Essential Resources.unitypackage'))
if not pkgs: sys.exit('open the project once so that Library/PackageCache exists')
t = tarfile.open(pkgs[0], 'r:gz'); ent = {}
for m in t.getmembers():
    if m.isfile():
        g, name = m.name.lstrip('./').split('/', 1); ent.setdefault(g, {})[name] = t.extractfile(m).read()
for g, f in ent.items():
    if 'pathname' not in f: continue
    path = os.path.join(root, f['pathname'].decode().splitlines()[0].strip())
    if path.endswith('.shadergraph'): continue  # HDRP only
    if 'asset' in f:
        os.makedirs(os.path.dirname(path), exist_ok=True); open(path, 'wb').write(f['asset'])
    else:
        os.makedirs(path, exist_ok=True)
    if 'asset.meta' in f: open(path + '.meta', 'wb').write(f['asset.meta'])
print('ok')
