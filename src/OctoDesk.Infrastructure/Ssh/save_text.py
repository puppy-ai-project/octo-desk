# Executed by the authenticated account using python3 -I. Document bytes arrive on stdin.
import hashlib
import os
import secrets
import stat
import sys

LIMIT = 50 * 1024 * 1024


def digest(fd):
    h = hashlib.sha256()
    os.lseek(fd, 0, os.SEEK_SET)
    total = 0
    while True:
        data = os.read(fd, 65536)
        if not data:
            return h.hexdigest()
        total += len(data)
        if total > LIMIT:
            raise ValueError("limit")
        h.update(data)


def version(st):
    return st.st_dev, st.st_ino, st.st_ctime_ns, st.st_size, st.st_mtime_ns


def attributes(fd):
    if sys.platform.startswith("linux"):
        names = os.listxattr(fd)
        if any(name in ("security.capability", "security.ima", "security.evm") for name in names):
            raise ValueError("privileged attributes")
        return {name: os.getxattr(fd, name) for name in names}
    if sys.platform == "darwin":
        import ctypes
        import errno
        lib = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)
        lib.acl_get_fd_np.restype = ctypes.c_void_p
        acl = lib.acl_get_fd_np(fd, 0x100)
        if acl:
            lib.acl_free(ctypes.c_void_p(acl))
            raise ValueError("extended ACL")
        if ctypes.get_errno() != errno.ENOENT or os.fstat(fd).st_flags:
            raise ValueError("unverified file flags")
        count = lib.flistxattr(fd, None, 0, 0)
        if not 0 <= count <= 65536:
            raise ValueError("attribute names")
        names = ctypes.create_string_buffer(count)
        if lib.flistxattr(fd, names, count, 0) != count:
            raise ValueError("attributes changed")
        result = {}
        for name in names.raw.split(b"\0"):
            if not name:
                continue
            size = lib.fgetxattr(fd, name, None, 0, 0, 0)
            if not 0 <= size <= 1048576:
                raise ValueError("attribute too large")
            buf = ctypes.create_string_buffer(size)
            if lib.fgetxattr(fd, name, buf, size, 0, 0) != size:
                raise ValueError("attributes changed")
            result[name] = buf.raw
        return result
    raise ValueError("unknown metadata capabilities")


def save(path, expected, intended, length, mtime):
    if not os.path.isabs(path) or not 0 <= length <= LIMIT:
        raise ValueError("invalid")
    directory, name = os.path.split(path)
    parent = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
    tmp = ".octodesk-" + secrets.token_hex(20)
    source = staged = None
    committed = False
    try:
        if expected != "new":
            source = os.open(name, os.O_RDWR | os.O_NONBLOCK | os.O_NOFOLLOW, dir_fd=parent)
            st = os.fstat(source)
            if not stat.S_ISREG(st.st_mode) or st.st_nlink != 1 or st.st_mode & 0o7000:
                return 3
            if (mtime != "-" and int(mtime) != st.st_mtime_ns // 1000000000) or digest(source) != expected:
                return 2
        staged = os.open(tmp, os.O_CREAT | os.O_EXCL | os.O_RDWR | os.O_NOFOLLOW, 0o600, dir_fd=parent)
        with os.fdopen(os.dup(staged), "wb") as output:
            remaining = length
            while remaining:
                chunk = sys.stdin.buffer.read(min(65536, remaining))
                if not chunk:
                    return 4
                output.write(chunk)
                remaining -= len(chunk)
        if digest(staged) != intended:
            return 3
        if source is not None:
            if os.fstat(staged).st_gid != st.st_gid or os.fstat(staged).st_uid != st.st_uid:
                os.fchown(staged, st.st_uid, st.st_gid)
            os.fchmod(staged, stat.S_IMODE(st.st_mode))
            if attributes(source) != attributes(staged):
                return 3
            copied = os.fstat(staged)
            if (copied.st_uid, copied.st_gid, copied.st_mode) != (st.st_uid, st.st_gid, st.st_mode):
                return 3
        os.fsync(staged)
        if source is None:
            os.link(tmp, name, src_dir_fd=parent, dst_dir_fd=parent, follow_symlinks=False)
        else:
            if digest(source) != expected or version(os.stat(name, dir_fd=parent, follow_symlinks=False)) != version(st):
                return 2
            os.replace(tmp, name, src_dir_fd=parent, dst_dir_fd=parent)
        committed = True
        result = os.stat(name, dir_fd=parent, follow_symlinks=False)
        if result.st_ino != os.fstat(staged).st_ino or digest(staged) != intended:
            return 5
        return 0
    except FileExistsError:
        return 2
    except (OSError, ValueError, AttributeError):
        return 5 if committed else 3
    finally:
        if staged is not None:
            try:
                if os.stat(tmp, dir_fd=parent, follow_symlinks=False).st_ino == os.fstat(staged).st_ino:
                    os.unlink(tmp, dir_fd=parent)
            except FileNotFoundError:
                pass
            os.close(staged)
        if source is not None:
            os.close(source)
        os.close(parent)


sys.exit(save(sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4]), sys.argv[5]))
