"""Where inputs come from and where outputs go. Everything is driven by environment variables."""
import os
import sys

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..', '..'))
OUT = os.environ.get('CNR_RESEARCH_OUT') or os.path.join(REPO, 'build', 'research')

GAME = os.path.join(OUT, 'game')
LIBIL2CPP = os.path.join(GAME, 'libil2cpp.so')
METADATA = os.path.join(GAME, 'global-metadata.dat')
LITERALS = os.path.join(OUT, 'literals.json')
IDENTS = os.path.join(OUT, 'idents.txt')
TYPES = os.path.join(OUT, 'types.txt')
CPP2IL_DLL = os.path.join(OUT, 'cpp2il_dll')
RVA = os.path.join(OUT, 'rva.tsv')
PROTOS = os.path.join(OUT, 'protos', 'all.fds')
SVCMAP = os.path.join(OUT, 'svcmap.txt')
ENDPOINTS = os.path.join(OUT, 'endpoints.json')

UNITY_VERSION = '2022.3.62f2'


def env(name, what):
    value = os.environ.get(name)
    if not value or not os.path.exists(value):
        sys.exit(f'{name} is not set or does not exist: point it at {what}')
    return value


def need(path, step):
    if not os.path.exists(path):
        sys.exit(f'{path} is missing: run "cnr-research {step}" first')
    return path
