"""Use the installed vendor descriptors and APIs in existing offline SDK projects."""
from pathlib import Path
import shutil

REPO = Path(__file__).resolve().parents[1]


def prepare_project(root, project, language):
    descriptors = [Path(root) / 'vendordeps' / (name + 'Vendordep.json') for name in ('Romi', 'XRP')]
    if not any(p.exists() for p in descriptors):
        return False
    if not all(p.is_file() and not p.is_symlink() for p in descriptors):
        raise ValueError('Training acceptance requires both installed vendor descriptors')
    (project / 'vendordeps').mkdir()
    for source in descriptors:
        shutil.copy2(source, project / 'vendordeps' / source.name)
    if language == 'java':
        destination = project / 'src/test/java/frc/robot/TrainingTest.java'
        source = REPO / 'packaging/training/TrainingTest.java'
    elif language == 'cpp':
        destination = project / 'src/main/cpp/Training.cpp'
        source = REPO / 'packaging/training/Training.cpp'
    else:
        raise ValueError('Unknown training acceptance language')
    shutil.copy2(source, destination)
    return True
