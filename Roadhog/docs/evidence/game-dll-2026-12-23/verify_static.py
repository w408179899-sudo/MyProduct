"""Offline address/layout comparison; never loads or runs the game DLL.

Requires capstone and Hex-Rays idapro. Set IDADIR to the installed IDA directory.
The baseline database is copied before opening, and is closed without saving.
Only its first original image segment is compared, not transformed code regions.
"""
import argparse
import collections
import hashlib
import json
import pathlib
import re
import shutil
import struct
import tempfile


def read_pe(path):
    data = path.read_bytes()
    if data[:2] != b'MZ':
        raise ValueError('Expected a PE file')
    pe = struct.unpack_from('<I', data, 0x3c)[0]
    if data[pe:pe + 4] != b'PE\0\0':
        raise ValueError('Invalid PE signature')
    machine, count, timestamp = struct.unpack_from('<HHI', data, pe + 4)
    opt = pe + 24
    if machine != 0x8664 or struct.unpack_from('<H', data, opt)[0] != 0x20b:
        raise ValueError('Expected x64 PE32+')
    base = struct.unpack_from('<Q', data, opt + 24)[0]
    size = struct.unpack_from('<I', data, opt + 56)[0]
    headers = struct.unpack_from('<I', data, opt + 60)[0]
    if not 0 < size <= 128 * 1024 * 1024:
        raise ValueError('Unexpected image size')
    image = bytearray(size)
    image[:headers] = data[:headers]
    table = opt + struct.unpack_from('<H', data, pe + 20)[0]
    for index in range(count):
        offset = table + index * 40
        _, rva, length, raw = struct.unpack_from('<IIII', data, offset + 8)
        if rva + length > size or raw + length > len(data):
            raise ValueError('Section outside file/image')
        image[rva:rva + length] = data[raw:raw + length]
    return image, dict(sha256=hashlib.sha256(data).hexdigest(), imagebase=hex(base),
                      machine=hex(machine), timestamp=hex(timestamp), size_of_image=hex(size))


def read_baseline(database):
    import idapro
    with tempfile.TemporaryDirectory(prefix='roadhog-static-') as temporary:
        copy = pathlib.Path(temporary) / 'baseline.i64'
        shutil.copyfile(database, copy)
        if idapro.open_database(str(copy), False) != 0:
            raise ValueError('Could not open copied baseline database')
        try:
            import ida_bytes
            import ida_funcs
            import ida_nalt
            import ida_segment
            import idautils
            base = ida_nalt.get_imagebase()
            segment = ida_segment.getseg(base + 0x1000)
            if segment is None or segment.start_ea != base + 0x1000:
                raise ValueError('Baseline does not have the expected original segment')
            original = ida_bytes.get_bytes(segment.start_ea, segment.end_ea - segment.start_ea)
            functions = []
            total = 0
            for address in idautils.Functions():
                total += 1
                function = ida_funcs.get_func(address)
                if segment.start_ea <= address < function.end_ea <= segment.end_ea:
                    functions.append((address - base, function.end_ea - address))
            return base, original, functions, dict(
                input_sha256=ida_nalt.retrieve_input_file_sha256().hex(),
                segment_start_rva=hex(segment.start_ea - base),
                segment_end_rva=hex(segment.end_ea - base), total_database_functions=total,
                limitation='Input hash identifies the original input; database patch history is unknown.')
        finally:
            idapro.close_database(False)


def compare(base, old, new, functions):
    from capstone import Cs, CS_ARCH_X86, CS_MODE_64
    from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_REG_RIP
    decoder = Cs(CS_ARCH_X86, CS_MODE_64)
    decoder.detail = True
    references = collections.defaultdict(list)
    counts = collections.Counter()
    failures = []
    call_examples = []
    for rva, length in functions:
        before = old[rva - 0x1000:rva - 0x1000 + length]
        after = new[rva:rva + length]
        instructions = list(decoder.disasm(before, base + rva))
        # RIP references are instruction-local and remain valid even if IDA's
        # enclosing function range contains alignment or jump-table bytes.
        for instruction in instructions:
            for operand in instruction.operands:
                if operand.type == X86_OP_MEM and operand.mem.base == X86_REG_RIP:
                    target = instruction.address + instruction.size + operand.mem.disp - base
                    references[target].append(dict(function_rva=hex(rva),
                        instruction_rva=hex(instruction.address - base),
                        instruction=instruction.mnemonic + ' ' + instruction.op_str,
                        bytes=instruction.bytes.hex()))
        if before == after:
            counts['byte_identical_functions'] += 1
            continue
        counts['changed_functions'] += 1
        updated = list(decoder.disasm(after, base + rva))
        if len(instructions) != len(updated):
            failures.append(dict(function_rva=hex(rva), reason='instruction count changed'))
            continue
        allowed = bytearray(before)
        for left, right in zip(instructions, updated):
            if left.bytes == right.bytes:
                continue
            # Permit only the rel32 operand of an existing call whose target is
            # outside the compared original segment in both images. This does
            # not establish behavioral equivalence of either target.
            if (left.address == right.address and left.size == right.size
                    and left.size in (5, 6) and left.bytes[-5] == right.bytes[-5] == 0xe8
                    and left.bytes[:-4] == right.bytes[:-4]
                    and left.mnemonic == right.mnemonic == 'call'
                    and len(left.operands) == len(right.operands) == 1
                    and left.operands[0].type == right.operands[0].type == X86_OP_IMM
                    and left.operands[0].imm >= base + 0x1000 + len(old)
                    and right.operands[0].imm >= base + 0x1000 + len(old)):
                offset = left.address - base - rva
                allowed[offset:offset + left.size] = right.bytes
                counts['changed_external_call_operands'] += 1
                if len(call_examples) < 5:
                    call_examples.append(dict(instruction_rva=hex(left.address - base),
                        before=left.op_str, after=right.op_str,
                        old_bytes=left.bytes.hex(), new_bytes=right.bytes.hex()))
        # Compare the entire range too: do not silently ignore undecoded tails.
        if allowed != after:
            failures.append(dict(function_rva=hex(rva), reason='change beyond external call operand'))
    return dict(counts), references, failures, call_examples


def source_addresses(repository, references, old, new):
    addresses = collections.defaultdict(list)
    for folder in ['Vmm', 'Login/Native', 'GameSessions']:
        for source in sorted((repository / 'Roadhog/Infrastructure' / folder).rglob('*.cs')):
            for number, line in enumerate(source.read_text(encoding='utf-8-sig').splitlines(), 1):
                if line.lstrip().startswith('//'):
                    continue
                for match in re.finditer(r'\b0x[0-9a-fA-F]+', line):
                    value = int(match.group(), 16)
                    # Image-size thresholds are not module-relative addresses.
                    size_threshold = re.search(r'cbImageSize\s*<\s*$', line[:match.start()])
                    if (0x600000 <= value < 0xe23000 and not size_threshold
                            or 'MethodRva =' in line):
                        addresses[value].append(dict(file=source.relative_to(repository).as_posix(),
                                                     line=number, source=line.strip()))
    return [dict(rva=hex(rva), source_locations=locations,
                 direct_rip_reference_count=len(references.get(rva, [])),
                 instruction_examples=references.get(rva, [])[:3],
                 old_new_16_bytes_equal=old[rva-0x1000:rva-0x1000+16] == new[rva:rva+16],
                 new_16_bytes=new[rva:rva+16].hex()) for rva, locations in sorted(addresses.items())]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--baseline', type=pathlib.Path, required=True)
    parser.add_argument('--binary', type=pathlib.Path, required=True)
    parser.add_argument('--repository', type=pathlib.Path, required=True)
    parser.add_argument('--output', type=pathlib.Path, required=True)
    args = parser.parse_args()
    image, new_metadata = read_pe(args.binary)
    base, original, functions, old_metadata = read_baseline(args.baseline)
    if hex(base) != new_metadata['imagebase']:
        raise ValueError('Image bases differ')
    counts, references, failures, call_examples = compare(base, original, image, functions)
    addresses = source_addresses(args.repository.resolve(), references, original, image)
    result = dict(baseline=old_metadata, updated=new_metadata,
        compared_functions=len(functions), compared_function_range_bytes=sum(n for _, n in functions),
        counts=counts, unexpected_changes=failures,
        total_rip_references=sum(map(len, references.values())),
        source_address_count=len(addresses), source_addresses=addresses,
        changed_call_examples=call_examples,
        limitations=['Static address/layout evidence only; no live gameplay or desktop deployment.',
                     'Functions outside the original first segment and changed call targets are not compared.',
                     'Source inventory covers literal module addresses in the named production adapter folders; derived addresses share their base.'])
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(dict(compared_functions=len(functions), counts=counts,
                          source_addresses=len(addresses), unexpected_changes=len(failures))))
    return 1 if failures else 0


if __name__ == '__main__':
    raise SystemExit(main())
