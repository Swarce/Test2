"""Runs Cpp2IL (built from source, path in CNR_CPP2IL) and the rvamap tool to produce build/research/rva.tsv."""
import os
import subprocess

from . import paths


def cpp2il(_args):
    exe = paths.env('CNR_CPP2IL', 'Cpp2IL.dll built from https://github.com/SamboyCoding/Cpp2IL')
    cmd = (['dotnet', exe] if exe.endswith('.dll') else [exe]) + [
        '--force-binary-path', paths.need(paths.LIBIL2CPP, 'extract'),
        '--force-metadata-path', paths.need(paths.METADATA, 'extract'),
        '--force-unity-version', paths.UNITY_VERSION,
        '--use-processor', 'attributeinjector', '--output-as', 'dll_default', '--output-to', paths.CPP2IL_DLL]
    print(' '.join(cmd))
    subprocess.run(cmd, check=True)


def rva(_args):
    proj = os.path.join(os.path.dirname(__file__), '..', 'rvamap', 'rvamap.csproj')
    subprocess.run(['dotnet', 'run', '--project', proj, '-c', 'Release', '--',
                    paths.need(paths.CPP2IL_DLL, 'cpp2il'), paths.RVA], check=True)
    print(f'{sum(1 for _ in open(paths.RVA))} methods -> {paths.RVA}')
