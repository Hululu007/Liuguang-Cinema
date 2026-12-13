"""Replay an ARM64 library's JNI algorithms in memory, without loading it into the host.

Requires unicorn and pyelftools. No network, files, Android identities, account data,
or Java portable algorithms are supplied to the emulated library.
"""
from __future__ import annotations
import argparse
import hashlib
import io
import json
import re
import struct
from pathlib import Path
from elftools.elf.elffile import ELFFile
from unicorn import Uc, UC_ARCH_ARM64, UC_MODE_ARM, UC_HOOK_CODE, UcError
from unicorn.arm64_const import UC_ARM64_REG_X0, UC_ARM64_REG_X1, UC_ARM64_REG_X2, UC_ARM64_REG_X3, UC_ARM64_REG_X4, UC_ARM64_REG_LR, UC_ARM64_REG_SP, UC_ARM64_REG_PC, UC_ARM64_REG_TPIDR_EL0


class Oracle:
    BASE, HEAP, STACK, STUBS, TABLES = 0x10000000, 0x40000000, 0x70000000, 0x80000000, 0x81000000
    REGS = (UC_ARM64_REG_X0, UC_ARM64_REG_X1, UC_ARM64_REG_X2, UC_ARM64_REG_X3, UC_ARM64_REG_X4)

    def __init__(self, library: bytes, loader_profile=False):
        self.uc = Uc(UC_ARCH_ARM64, UC_MODE_ARM)
        self.uc.mem_map(self.BASE, 0x800000)
        self.uc.mem_map(self.HEAP, 0x4000000)
        self.uc.mem_map(self.STACK, 0x200000)
        self.uc.mem_map(self.STUBS, 0x100000)
        self.uc.mem_map(self.TABLES, 0x10000)
        self.next_heap = self.HEAP
        self.objects = {}
        self.hooks = {}
        self.methods = {}
        self.pending_exception = False
        self.host_calls = set()
        self.environment_requests = []
        self.loader_profile = loader_profile
        self.files = {}
        self.failure = None
        self.stop = self.STUBS + 0xff000
        self.executable_ranges = []
        self.uc.mem_write(self.stop, bytes.fromhex('c0035fd6'))
        self.uc.hook_add(UC_HOOK_CODE, self.hook, begin=self.STUBS, end=self.STUBS + 0xfffff)
        elf = ELFFile(io.BytesIO(library))
        if elf['e_machine'] != 'EM_AARCH64':
            raise ValueError('Only ARM64 ELF is supported')
        for segment in elf.iter_segments():
            if segment['p_type'] == 'PT_LOAD':
                self.uc.mem_write(self.BASE + segment['p_vaddr'], segment.data())
                if segment['p_flags'] & 1:
                    self.executable_ranges.append((self.BASE + segment['p_vaddr'], self.BASE + segment['p_vaddr'] + segment['p_filesz']))
        symbols = elf.get_section_by_name('.dynsym')
        imports = {}
        for section in elf.iter_sections():
            if section['sh_type'] != 'SHT_RELA':
                continue
            for reloc in section.iter_relocations():
                kind, symbol = reloc['r_info_type'], reloc['r_info_sym']
                if kind == 1027:
                    value = self.BASE + reloc['r_addend']
                elif kind in (257, 1025, 1026):
                    item = symbols.get_symbol(symbol)
                    if item['st_shndx'] != 'SHN_UNDEF':
                        value = self.BASE + item['st_value'] + reloc['r_addend']
                    else:
                        value = imports.setdefault(item.name, self.stub('libc:' + item.name))
                else:
                    raise ValueError('Unsupported relocation ' + str(kind))
                self.put64(self.BASE + reloc['r_offset'], value)
        self.env = self.TABLES
        self.vm = self.TABLES + 0x100
        self.put64(self.env, self.TABLES + 0x1000)
        self.put64(self.vm, self.TABLES + 0x3000)
        for index in range(234):
            self.put64(self.TABLES + 0x1000 + index * 8, self.stub('jni:' + str(index)))
        for index in range(8):
            self.put64(self.TABLES + 0x3000 + index * 8, self.stub('vm:' + str(index)))
        self.uc.reg_write(UC_ARM64_REG_TPIDR_EL0, self.TABLES + 0x4000)
        self.on_load = self.BASE + next(s['st_value'] for s in symbols.iter_symbols() if s.name == 'JNI_OnLoad')

    def stub(self, name):
        address = self.STUBS + len(self.hooks) * 8
        self.hooks[address] = name
        self.uc.mem_write(address, bytes.fromhex('c0035fd6'))
        return address

    def alloc(self, size):
        if size < 0 or size > 32 * 1024 * 1024:
            raise ValueError('Allocation exceeds oracle limit')
        address = self.next_heap
        self.next_heap += (max(size, 1) + 15) & ~15
        if self.next_heap >= self.HEAP + 0x4000000:
            raise ValueError('Oracle heap exhausted')
        return address

    def blob(self, data):
        address = self.alloc(len(data) + 1)
        self.uc.mem_write(address, bytes(data) + b'\0')
        return address

    def obj(self, value):
        address = self.alloc(16)
        self.objects[address] = value
        return address

    def get64(self, address):
        return struct.unpack('<Q', self.uc.mem_read(address, 8))[0]

    def put64(self, address, value):
        self.uc.mem_write(address, struct.pack('<Q', value & ((1 << 64) - 1)))

    def cstring(self, address, limit=1024 * 1024):
        if not address:
            return b''
        data = bytearray()
        for i in range(limit):
            ch = self.uc.mem_read(address + i, 1)[0]
            if not ch:
                return bytes(data)
            data.append(ch)
        raise ValueError('Unterminated native string')

    def hook(self, uc, address, size, _):
        if address == self.stop:
            uc.emu_stop()
            return
        name = self.hooks.get(address)
        if name is None:
            self.failure = RuntimeError('Unknown host trampoline')
            uc.emu_stop()
            return
        try:
            args = [uc.reg_read(reg) for reg in self.REGS]
            result = self.dispatch(name, args)
            uc.reg_write(UC_ARM64_REG_X0, (result or 0) & ((1 << 64) - 1))
        except Exception as error:
            self.failure = error
            uc.emu_stop()

    def dispatch(self, name, a):
        self.host_calls.add(name)
        if name == 'vm:6':
            self.put64(a[1], self.env)
            return 0
        if name.startswith('jni:'):
            return self.jni(int(name[4:]), a)
        if name in ('libc:malloc',):
            return self.alloc(a[0])
        if name in ('libc:free', 'libc:__cxa_finalize'):
            return 0
        if name in ('libc:memcpy', 'libc:__memcpy_chk'):
            self.uc.mem_write(a[0], bytes(self.uc.mem_read(a[1], a[2])))
            return a[0]
        if name == 'libc:__memset_chk':
            self.uc.mem_write(a[0], bytes([a[1] & 255]) * a[2])
            return a[0]
        if name in ('libc:__strlen_chk',):
            return len(self.cstring(a[0]))
        if name == 'libc:strcmp':
            x, y = self.cstring(a[0]), self.cstring(a[1])
            return (x > y) - (x < y)
        if name == 'libc:memcmp':
            x, y = bytes(self.uc.mem_read(a[0], a[2])), bytes(self.uc.mem_read(a[1], a[2]))
            return (x > y) - (x < y)
        if name == 'libc:getenv':
            key = self.cstring(a[0]).decode('ascii', 'replace')
            self.environment_requests.append(key)
            if self.loader_profile and key == 'wcnmwcnm':
                # Fixed loader-protocol marker observed in this ELF's strcmp,
                # not an account, certificate or Android application identity.
                return self.blob(b'aowushinidie')
            return 0
        if name == 'libc:fopen' and self.cstring(a[0]) == b'/proc/self/cmdline':
            handle = self.alloc(16)
            self.files[handle] = io.BytesIO(b'native-amns-oracle\0')
            return handle
        if name == 'libc:fread' and a[3] in self.files:
            data = self.files[a[3]].read(a[1] * a[2])
            self.uc.mem_write(a[0], data)
            return len(data) // a[1] if a[1] else 0
        if name == 'libc:fclose' and a[0] in self.files:
            self.files.pop(a[0])
            return 0
        if name == 'libc:arc4random_buf':
            # Entropy is not application identity. Its exact value is irrelevant
            # to deterministic digest/vector functions, and recorded explicitly.
            data = hashlib.shake_256(b'memory-only-oracle-entropy').digest(a[1])
            self.uc.mem_write(a[0], data)
            return 0
        if name == 'libc:strtoll':
            text = self.cstring(a[0]).decode('ascii')
            prefix = re.match(r'\s*[+-]?', text).end()
            base = a[2]
            start = prefix
            if base in (0, 16) and text[start:start + 2].lower() == '0x':
                start += 2
                base = 16
            if base == 0:
                base = 8 if text[start:start + 1] == '0' else 10
            end = start
            while end < len(text) and text[end].lower() in '0123456789abcdefghijklmnopqrstuvwxyz'[:base]:
                end += 1
            valid = end > start
            consumed = end if valid else 0
            if a[1]:
                self.put64(a[1], a[0] + consumed)
            value = int(text[start:end], base) if valid else 0
            return -value if '-' in text[:prefix] else value
        # No simulated Android files, process identities, certificates or system
        # calls: a new native dependency must be investigated rather than guessed.
        raise RuntimeError('Unsupported native host call: ' + name + ' args=' + str(a[:3]))

    def jni(self, index, a):
        if index == 4:
            return 0x10006
        if index == 6:
            return self.obj(('class', self.cstring(a[1]).decode()))
        if index in (33, 113):
            owner = self.objects[a[1]]
            return self.obj(('method', owner, self.cstring(a[2]).decode(), self.cstring(a[3]).decode()))
        if index == 31 and self.objects[a[1]] == ('application', 'tv.desktop'):
            return self.obj(('class', 'android/app/Application'))
        if index == 31 and self.objects[a[1]] == ('application-info', 'tv.desktop'):
            return self.obj(('class', 'android/content/pm/ApplicationInfo'))
        if index == 94:
            raise RuntimeError('Native initialization requires Java field: ' + str(self.objects[a[1]]) + '.' + self.cstring(a[2]).decode() + ':' + self.cstring(a[3]).decode())
        if index in (34, 35, 36, 114, 115, 116):
            method = self.objects[a[2]]
            if method == ('method', ('class', 'com/github/catvod/spider/AwInit'), 'context', '()Landroid/app/Application;'):
                return self.obj(('application', 'tv.desktop'))
            if method[2:] == ('getPackageName', '()Ljava/lang/String;') and self.objects.get(a[1]) == ('application', 'tv.desktop'):
                return self.obj(modified_utf8('tv.desktop'))
            if method[2:] == ('getApplicationInfo', '()Landroid/content/pm/ApplicationInfo;') and self.objects.get(a[1]) == ('application', 'tv.desktop'):
                return self.obj(('application-info', 'tv.desktop'))
            raise RuntimeError('Unsupported Java host method: ' + str(method))
        if index == 215:
            for i in range(a[3]):
                entry = a[2] + i * 24
                name = self.cstring(self.get64(entry)).decode()
                signature = self.cstring(self.get64(entry + 8)).decode()
                self.methods[(name, signature)] = self.get64(entry + 16)
            return 0
        if index in (21, 25):
            return a[1]
        if index in (192, 223):
            if a[3] != 2:
                self.objects[a[1]][:] = self.uc.mem_read(a[2], len(self.objects[a[1]]))
            return 0
        if index in (22, 23, 170):
            return 0
        if index in (15, 228):
            return int(self.pending_exception)
        if index == 17:
            self.pending_exception = False
            return 0
        if index == 14:
            self.pending_exception = True
            return 0
        if index == 169:
            return self.blob(self.objects[a[1]])
        if index == 168:
            return len(self.objects[a[1]])
        if index == 171:
            return len(self.objects[a[1]])
        if index == 176:
            return self.obj(bytearray(a[1]))
        if index in (184, 222):
            return self.blob(self.objects[a[1]])
        if index == 200:
            self.uc.mem_write(a[4], bytes(self.objects[a[1]][a[2]:a[2] + a[3]]))
            return 0
        if index == 208:
            self.objects[a[1]][a[2]:a[2] + a[3]] = self.uc.mem_read(a[4], a[3])
            return 0
        raise RuntimeError('Unsupported JNI slot: ' + str(index))

    def invoke(self, address, args):
        self.failure = None
        self.pending_exception = False
        self.uc.reg_write(UC_ARM64_REG_SP, self.STACK + 0x1f0000)
        self.uc.reg_write(UC_ARM64_REG_LR, self.stop)
        for reg, value in zip(self.REGS, args):
            self.uc.reg_write(reg, value)
        try:
            self.uc.emu_start(address, self.stop, count=100_000_000)
        except UcError as error:
            raise RuntimeError(f'Native CPU failure at {self.uc.reg_read(UC_ARM64_REG_PC):x}: {error}') from error
        if self.failure:
            raise self.failure
        if self.uc.reg_read(UC_ARM64_REG_PC) != self.stop:
            raise RuntimeError('Native instruction budget exhausted')
        return self.uc.reg_read(UC_ARM64_REG_X0)

    def initialize(self):
        result = self.invoke(self.on_load, [self.vm, 0])
        if result != 0x10006 or not self.methods:
            raise RuntimeError('Native registration did not complete: ' + hex(result))

    def discover_standalone_functions(self):
        """Read ELF JNI metadata after its own string initialization; never patch instructions.

        Only pure byte/string functions are exposed. Android-context, network,
        process-launch and application-signature entrypoints are not invoked.
        """
        try:
            self.initialize()
            return 'complete'
        except RuntimeError as error:
            boundary = str(error)
            if 'Unsupported Java host method:' not in boundary:
                raise
        image = bytes(self.uc.mem_read(self.BASE, 0x800000))
        for name in ('extDe', 'md5', 'sha1', 'sha256', 'hmacSha1', 'hmacSha256', 'MyXo', 'czlc',
                     'aesCbcEncrypt', 'aesCbcDecrypt', 'aesEcbEncrypt', 'aesEcbDecrypt', 'awSign'):
            offset = image.find(name.encode() + b'\0')
            if offset < 0:
                continue
            pointer = struct.pack('<Q', self.BASE + offset)
            cursor = image.find(pointer)
            candidates = []
            while cursor >= 0:
                signature, function = struct.unpack_from('<QQ', image, cursor + 8)
                if self.BASE <= signature < self.BASE + len(image) and any(lo <= function < hi for lo, hi in self.executable_ranges):
                    descriptor = self.cstring(signature, 256).decode('ascii')
                    if re.fullmatch(r'\((?:\[B|Ljava/lang/String;)+\)\[B', descriptor):
                        candidates.append((descriptor, function))
                cursor = image.find(pointer, cursor + 1)
            if len(set(candidates)) != 1:
                raise RuntimeError('Ambiguous or missing ELF JNI entry: ' + name)
            descriptor, function = candidates[0]
            self.methods[(name, descriptor)] = function
        if not self.methods:
            raise RuntimeError('No standalone JNI functions were identified')
        return boundary

    def run_case(self, sample):
        if 'arguments' in sample:
            method=sample['method']; args=[]; types=[]
            for item in sample['arguments']:
                kind=item['type']; value=item.get('value')
                if kind=='bytes':
                    types.append('[B');args.append(0 if value is None else self.obj(bytearray.fromhex(value)))
                elif kind=='string':
                    types.append('Ljava/lang/String;');args.append(0 if value is None else self.obj(modified_utf8(value)))
                else:
                    raise ValueError('Unsupported chosen-input JNI type')
            signature='('+''.join(types)+')[B'
        elif 'input' in sample:
            method, signature = 'extDe', '(Ljava/lang/String;)[B'
            value = sample['input']
            args = [0 if value is None else self.obj(modified_utf8(value))]
        else:
            method = sample['method']
            values = sample['inputsHex']
            signature = '(' + '[B' * len(values) + ')[B'
            args = [0 if value is None else self.obj(bytearray.fromhex(value)) for value in values]
        address = self.methods[(method, signature)]
        result = self.invoke(address, [self.env, 0, *args])
        if self.pending_exception:
            raise RuntimeError('Native function raised a JNI exception')
        return None if result == 0 else bytes(self.objects[result]).hex()


def modified_utf8(value):
    units = struct.unpack('>' + 'H' * (len(value.encode('utf-16-be', 'surrogatepass')) // 2), value.encode('utf-16-be', 'surrogatepass'))
    data = bytearray()
    for c in units:
        if 1 <= c <= 127:
            data.append(c)
        elif c <= 2047:
            data.extend((0xc0 | (c >> 6), 0x80 | (c & 63)))
        else:
            data.extend((0xe0 | (c >> 12), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63)))
    return data


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('library', type=Path)
    parser.add_argument('--fixtures', nargs='*', type=Path, default=[])
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--loader-profile', action='store_true', help='Model the observed fixed loader marker and the actual tv.desktop host context; never impersonate an Android app')
    parser.add_argument('--standalone-functions', action='store_true', help='Verify pure algorithms via their ELF JNI table when Android-context initialization cannot complete')
    args = parser.parse_args()
    library = args.library.read_bytes()
    oracle = Oracle(library, args.loader_profile)
    initialization = oracle.discover_standalone_functions() if args.standalone_functions else oracle.initialize()
    output = {'librarySha256': hashlib.sha256(library).hexdigest(), 'initialization': initialization,
              'entrypoints': 'ELF JNI table; native instructions unchanged' if args.standalone_functions else 'JNI registration',
              'methods': [list(key) + [hex(value - oracle.BASE)] for key, value in oracle.methods.items()], 'fixtures': []}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    for fixture_path in args.fixtures:
        fixture = json.loads(fixture_path.read_text(encoding='utf-8-sig'))
        observed = []
        for index, sample in enumerate(fixture['cases']):
            actual = oracle.run_case(sample)
            observation = {'case': index, 'outputHex': actual}
            if 'outputHex' in sample:
                observation['matchesExistingOracle'] = actual == sample['outputHex']
            observed.append(observation)
            if index % 20 == 0:
                print(f'{fixture_path.name}: {index + 1}/{len(fixture["cases"])}', flush=True)
        output['fixtures'].append({'file': fixture_path.name, 'fixtureSha256': hashlib.sha256(fixture_path.read_bytes()).hexdigest(), 'cases': observed})
        args.output.write_text(json.dumps(output, indent=2) + '\n', encoding='utf-8')
    output['hostCalls'] = sorted(oracle.host_calls)
    args.output.write_text(json.dumps(output, indent=2) + '\n', encoding='utf-8')
    print(json.dumps({'librarySha256': output['librarySha256'], 'entrypoints': len(oracle.methods), 'cases': sum(len(f['cases']) for f in output['fixtures']), 'mismatches': sum(c.get('matchesExistingOracle') is False for f in output['fixtures'] for c in f['cases'])}), flush=True)


if __name__ == '__main__':
    main()
