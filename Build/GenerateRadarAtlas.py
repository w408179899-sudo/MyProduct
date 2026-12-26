"""Build the embedded radar reference index. Run from the repository root.

python Build/GenerateRadarAtlas.py TABLES NAVIGATION CLASSIC_ZIP OUTPUT
TABLES is a directory with 71346 zhCN 1349477.db2 and 1353545.db2, or the local wowf installation.
NAVIGATION contains navigation-maps.json and navigation-data.zip (71139).
CLASSIC_ZIP is the archive of cmangos/classic-db at 75b293560ece575fd444929be13effb22e7c544d.
"""
import collections
import csv
import gzip
import io
import json
import math
import re
import sys
import zipfile
from pathlib import Path
from struct import unpack_from

tables, navigation, classic, output = map(Path, sys.argv[1:])


def read_table(file_id):
    table = tables / f'{file_id}.db2'
    if table.exists():
        return table.read_bytes()
    import ctypes as c

    class Options(c.Structure):
        _fields_ = [('size', c.c_size_t), ('directory', c.c_wchar_p), ('product', c.c_wchar_p),
                    ('optional', c.c_void_p * 5), ('locale', c.c_uint), ('flags', c.c_uint), ('tail', c.c_void_p * 2)]

    casc = c.WinDLL(str(Path('Wow/Native/Casc/CascLib.dll').resolve()), use_last_error=True)
    for func in (casc.CascOpenStorageEx, casc.CascOpenFile, casc.CascGetFileSize64, casc.CascReadFile):
        func.restype = c.c_bool
    options = Options(c.sizeof(Options), str(tables.resolve()), 'wowf', locale=0x40)
    storage, handle = c.c_void_p(), c.c_void_p()
    if not casc.CascOpenStorageEx(None, c.byref(options), 0, c.byref(storage)):
        raise c.WinError(c.get_last_error())
    try:
        if not casc.CascOpenFile(storage, c.c_void_p(file_id), 0x40, 0x13, c.byref(handle)):
            raise c.WinError(c.get_last_error())
        size, read = c.c_uint64(), c.c_uint()
        if not casc.CascGetFileSize64(handle, c.byref(size)):
            raise c.WinError(c.get_last_error())
        buf = c.create_string_buffer(size.value)
        if not casc.CascReadFile(handle, buf, size.value, c.byref(read)) or read.value < 244:
            raise IOError(f'Cannot read {file_id} ({read.value}/{size.value}, error {c.get_last_error()})')
        return buf.raw[:read.value]
    finally:
        if handle.value:
            casc.CascCloseFile(handle)
        casc.CascCloseStorage(storage)


def names(file_id, expected_layout):
    data = read_table(file_id)
    total, _, size, _, _, layout = unpack_from('<6I', data, 136)
    key, start, count, length, _, ids, _, _, copies = unpack_from('<Q8I', data, 204)
    if data[:4] != b'WDC5' or layout != expected_layout or key or ids != count * 4 or copies:
        raise ValueError(f'Unexpected DB2 layout for {file_id}')
    end = start + size * count + length
    if end + ids > len(data):
        raise ValueError(f"Incomplete first section for {file_id}")
    result = {}
    for i, entry in enumerate(unpack_from(f'<{count}I', data, end)):
        field = start + i * size + 4
        offset = unpack_from('<I', data, field)[0]
        if offset:
            pos = field + offset - (total - count) * size
            if not start + size * count <= pos < end:
                raise ValueError(entry)
            result[entry] = data[pos:data.index(0, pos, end)].decode()
    return result


def chunks(data, tag):
    offset = 0
    while offset < len(data):
        kind, size = unpack_from('<4sI', data, offset)
        offset += 8
        if kind == tag[::-1]:
            yield memoryview(data)[offset:offset + size]
        offset += size


def regions(points):
    # Connected components keep disjoint regions separate. Anchor inside an actual cell.
    while points:
        origin = min(points)
        group = [origin]
        points.remove(origin)
        for x, y in group:
            for cell in ((x-1, y), (x+1, y), (x, y-1), (x, y+1)):
                if cell in points:
                    points.remove(cell)
                    group.append(cell)
        center = tuple(sum(axis) / len(group) for axis in zip(*group))
        yield min(group, key=lambda cell: math.dist(center, cell)), len(group)


maps = names(1349477, 0xD43AFAC3)
areas = names(1353545, 2576725911)
# The zhCN client keeps these test and unused names in English. Preserve the searchable original.
aliases = {'Scott Test': '斯科特测试区', 'CashTest': '现金测试区',
           '<unused>StormwindPrison': '暴风城监狱（未使用）', "Collin's Test": '科林测试区',
           '<unused> Monastery': '修道院（未使用）', 'GM Island': '管理员岛'}
for table in (maps, areas):
    for key, label in table.items():
        if label in aliases:
            table[key] = f'{aliases[label]} · {label}'
rows = collections.defaultdict(list)
seen = set()
catalog = json.loads((navigation / 'navigation-maps.json').read_text(encoding='utf-8-sig'))
wdts = {int(i): int(w) for i, w in re.findall(r'new\((\d+), (\d+),', Path(
    'Wow/Infrastructure/Paths/WowNavigationMaps.cs').read_text())}
with zipfile.ZipFile(navigation / 'navigation-data.zip') as archive:
    for item in catalog['Maps']:
        if not item['Included']:
            continue
        mid = item['Id']
        rows[mid].append((0, 0, 0, 0, 0, 'Map', maps.get(mid, item['Name'])))
        index = next(chunks(archive.read(f'{wdts[mid]}.bin'), b'MAID'), b'')
        groups = collections.defaultdict(set)
        levels = {}
        for offset in range(0, len(index), 32):
            tile = unpack_from('<I', index, offset)[0]
            if not tile:
                continue
            for cell in chunks(archive.read(f'{tile}.bin'), b'MCNK'):
                area = unpack_from('<I', cell, 52)[0]
                if not area:
                    continue
                x, y, z = unpack_from('<3f', cell, 104)
                key = round(x * .03), round(y * .03)
                groups[area].add(key)
                levels[key] = z + unpack_from('<f', cell, 136 + 72 * 4)[0]
        seen.update(groups)
        for area, cells in sorted(groups.items()):
            if area not in areas:
                continue
            for (x, y), count in regions(cells):
                rows[mid].append((0, (x-.5)/.03, (y-.5)/.03, levels[x, y], count,
                                  'Region' if count >= 500 else 'Town', areas[area]))
print('area ids', len(seen), 'unmatched', sorted(seen - areas.keys()), flush=True)

def columns(row):
    return next(csv.reader([row], quotechar="'", escapechar='\\', skipinitialspace=True))


with zipfile.ZipFile(classic) as archive:
    locale = next(n for n in archive.namelist() if n.endswith('Chinese/locales_creature.sql'))
    chinese = {}
    titles = {}
    for line in archive.read(locale).decode().splitlines():
        if ' VALUES (' in line:
            key, name, title = columns(line.split(' VALUES (', 1)[1].rstrip(');'))
            if title and title != 'NULL':
                titles[int(key)] = title
            chinese[int(key)] = name
    templates = {}
    mailboxes = set()
    objects = []
    spawns = []
    quests = set()
    values = re.compile(r"\(((?:[^()']|'(?:[^'\\]|\\.)*')*)\)")
    full = next(n for n in archive.namelist() if '/Full_DB/' in n and n.endswith('.sql.gz'))
    with gzip.open(io.BytesIO(archive.read(full)), 'rt', encoding='utf8') as source:
        for line in source:
            if not line.startswith('INSERT INTO '):
                continue
            table = line.split(' ', 3)[2].strip(chr(96))
            if table == 'gameobject_template':
                mailboxes.update(int(row.split(',')[0]) for row in values.findall(line)
                                 if row.split(',')[1] == '19')
            elif table == 'gameobject':
                objects.extend(row.split(',') for row in values.findall(line))
            elif table == 'creature_template':
                for row in values.findall(line):
                    fields = columns(row)
                    templates[int(fields[0])] = fields[1], int(fields[16])
            elif table == 'creature':
                spawns.extend(row.split(',') for row in values.findall(line))
            elif table == 'creature_questrelation':
                quests.update(int(row.split(',')[0]) for row in values.findall(line))

counts = collections.Counter()
for spawn in spawns:
    entry, mid = map(int, spawn[1:3])
    if mid not in rows or entry not in templates:
        counts['missing template' if entry else 'variable spawn'] += 1
        continue
    xyz = tuple(map(float, spawn[4:7]))
    if not all(math.isfinite(v) and abs(v) < 20000 for v in xyz):
        raise ValueError(spawn)
    name, flags = templates[entry]
    kinds = [kind for bit, kind in [(4, 'Vendor'), (16384, 'Repair'), (8, 'Flight'),
             (4096, 'Auction'), (128, 'Inn'), (256, 'Bank'), (16, 'Trainer')] if flags & bit]
    if entry in quests or flags & 2:
        kinds.append('Quest')
    if not kinds:
        kinds.append('Npc' if flags else 'Creature')
    name = chinese.get(entry) or name
    counts['localized' if re.search('[一-龥]', name) else 'fallback'] += 1
    rows[mid].append((entry, *xyz, int(spawn[11]), ','.join(kinds), name))
boxes = sorted({(int(obj[2]), *map(float, obj[4:7])) for obj in objects if int(obj[1]) in mailboxes})
Path(output).with_name('RadarMailboxes.tsv').write_text(
    ''.join(f'{mid}\t{x:.3f}\t{y:.3f}\t{z:.3f}\n' for mid, x, y, z in boxes), encoding='utf8')
trainers = {i for records in rows.values() for i, _, _, _, _, kind, _ in records if 'Trainer' in kind}
Path(output).with_name('RadarTrainers.tsv').write_text(
    ''.join(f'{i}\t{titles[i]}\n' for i in sorted(trainers & titles.keys())), encoding='utf8')
print(len(spawns), counts, 'maps', len(rows))
with zipfile.ZipFile(output, 'w', compression=zipfile.ZIP_DEFLATED) as atlas:
    if seen - areas.keys() or max(seen) > 65535:
        raise ValueError('Unexpected terrain area identifiers')
    labels = ''.join(f'{i}\t{areas[i]}\n' for i in sorted(seen))
    atlas.writestr(zipfile.ZipInfo('areas'), labels.encode(), compress_type=zipfile.ZIP_DEFLATED)
    for mid, records in sorted(rows.items()):
        data = ''.join(f'{i}\t{x:.3f}\t{y:.3f}\t{z:.3f}\t{v}\t{kind}\t{name.strip()}\n'
                       for i, x, y, z, v, kind, name in records)
        atlas.writestr(zipfile.ZipInfo(str(mid)), data.encode(), compress_type=zipfile.ZIP_DEFLATED)
