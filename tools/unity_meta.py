#!/usr/bin/env python3
"""Create / check Unity .meta files for the local UPM package core/ (50-unity-client §1).

Unity needs a committed .meta next to every file and folder of a package; folders ending in '~' and hidden
entries are ignored by Unity and get none. GUIDs are derived from the package-relative path (md5), so running
this script on any machine produces the same GUID for the same path and never collides between agents.

  python3 tools/unity_meta.py            # create missing metas, delete orphaned ones
  python3 tools/unity_meta.py --check    # exit 1 if anything is missing/orphaned (CI / gate)
"""
import hashlib
import os
import sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "core")
PACKAGE = "jp.class-tensei.core"

FOOTER = "  userData: \n  assetBundleName: \n  assetBundleVariant: \n"


def guid(rel):
    return hashlib.md5((PACKAGE + "/" + rel.replace(os.sep, "/")).encode("utf-8")).hexdigest()


def meta_for(rel, is_dir):
    g = guid(rel)
    head = "fileFormatVersion: 2\nguid: %s\n" % g
    if is_dir:
        return head + "folderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n" + FOOTER
    ext = os.path.splitext(rel)[1].lower()
    name = os.path.basename(rel)
    if ext == ".cs":
        return head + ("MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n"
                       "  executionOrder: 0\n  icon: {instanceID: 0}\n") + FOOTER
    if ext == ".asmdef":
        return head + "AssemblyDefinitionImporter:\n  externalObjects: {}\n" + FOOTER
    if ext == ".dll":
        return head + ("PluginImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  iconMap: {}\n"
                       "  executionOrder: {}\n  defineConstraints: []\n  isPreloaded: 0\n  isOverridable: 0\n"
                       "  isExplicitlyReferenced: 0\n  validateReferences: 1\n  platformData:\n"
                       "  - first:\n      Any: \n    second:\n      enabled: 1\n      settings: {}\n"
                       "  - first:\n      Editor: Editor\n    second:\n      enabled: 0\n      settings:\n"
                       "        DefaultValueInitialized: true\n") + FOOTER
    if name == "package.json":
        return head + "PackageManifestImporter:\n  externalObjects: {}\n" + FOOTER
    if ext in (".json", ".md", ".txt", ".xml", ".yaml", ".csv"):
        return head + "TextScriptImporter:\n  externalObjects: {}\n" + FOOTER
    return head + "DefaultImporter:\n  externalObjects: {}\n" + FOOTER


def walk():
    """Yields (rel, is_dir) for every entry Unity imports."""
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dirnames[:] = sorted(d for d in dirnames if not d.endswith("~") and not d.startswith("."))
        for d in dirnames:
            yield os.path.relpath(os.path.join(dirpath, d), ROOT), True
        for f in sorted(filenames):
            if f.startswith(".") or f.endswith(".meta") or f.endswith("~"):
                continue
            yield os.path.relpath(os.path.join(dirpath, f), ROOT), False


def main():
    check = "--check" in sys.argv
    wanted = {}
    for rel, is_dir in walk():
        wanted[rel + ".meta"] = meta_for(rel, is_dir)
    problems = []
    for meta, content in sorted(wanted.items()):
        path = os.path.join(ROOT, meta)
        if not os.path.exists(path):
            problems.append("missing " + meta)
            if not check:
                with open(path, "w", newline="\n") as f:
                    f.write(content)
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dirnames[:] = [d for d in dirnames if not d.endswith("~") and not d.startswith(".")]
        for f in filenames:
            if f.endswith(".meta"):
                rel = os.path.relpath(os.path.join(dirpath, f), ROOT)
                if rel not in wanted:
                    problems.append("orphan " + rel)
                    if not check:
                        os.remove(os.path.join(ROOT, rel))
    for p in problems:
        print(p)
    if check and problems:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
