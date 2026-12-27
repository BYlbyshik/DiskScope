import contextlib
import datetime
import json
import os
import re
import stat
import sys
import urllib.parse
import uuid

DIRECTORY = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
LINUX_FILESYSTEMS = {
    b"ext2", b"ext3", b"ext4", b"xfs", b"btrfs", b"f2fs", b"zfs",
    b"bcachefs", b"overlay", b"lxfs", b"wslfs", b"rootfs",
}


def emit(*values):
    print(json.dumps(values, ensure_ascii=True, separators=(",", ":")))


def mount_table():
    def unescape(path):
        return re.sub(rb"\\([0-7]{3})", lambda match: bytes([int(match[1], 8)]), path)

    with open("/proc/self/mountinfo", "rb") as stream:
        return {
            left.split()[0]: (unescape(left.split()[4]), right.split()[0])
            for left, right in (line.split(b" - ", 1) for line in stream)
        }


def mount_id(fd):
    with open(f"/proc/self/fdinfo/{fd}", "rb") as stream:
        for line in stream:
            if line.startswith(b"mnt_id:"):
                return line.split()[1]
    raise ValueError("WSL не вернул идентификатор точки монтирования.")


def parts(path):
    if not path.startswith(b"/") or any(piece in (b".", b"..") for piece in path.split(b"/")):
        raise ValueError("Требуется абсолютный путь Linux без переходов . и ...")
    return [piece for piece in path.split(b"/") if piece]


def under(path, parent):
    return path == parent or path.startswith(parent.rstrip(b"/") + b"/")


def open_path(path):
    fd = os.open(b"/", DIRECTORY)
    try:
        for component in parts(path):
            next_fd = os.open(component, DIRECTORY, dir_fd=fd)
            os.close(fd)
            fd = next_fd
        return fd
    except BaseException:
        os.close(fd)
        raise


def check_mount(fd, allowed):
    if mount_id(fd) != allowed:
        raise ValueError("Переход через точку монтирования запрещён.")


def native_mount(fd, mounts):
    current = mount_id(fd)
    if current not in mounts or mounts[current][1] not in LINUX_FILESYSTEMS:
        raise ValueError("Выберите файловую систему Linux. Windows-диски и сетевые тома пропускаются.")
    return current



def report_volume(fd):
    usage = os.fstatvfs(fd)
    emit("v", usage.f_bfree * usage.f_frsize, usage.f_bavail * usage.f_frsize,
         usage.f_blocks * usage.f_frsize)


def walk(root_fd, root, allowed, excluded):
    device = os.fstat(root_fd).st_dev
    report_volume(root_fd)
    stack = [(root_fd, root, os.scandir(root_fd))]
    try:
        while stack:
            fd, parent, entries = stack[-1]
            try:
                entry = next(entries, None)
            except OSError:
                emit("e")
                entry = None
            if entry is None:
                entries.close()
                stack.pop()
                if fd != root_fd:
                    os.close(fd)
                    emit("u")
                continue

            name = os.fsencode(entry.name)
            path = os.path.join(parent, name)
            if path in excluded:
                emit("m")
                continue
            try:
                display = name.decode("utf-8")
                info = entry.stat(follow_symlinks=False)
                if info.st_dev != device:
                    emit("m")
                elif stat.S_ISLNK(info.st_mode):
                    emit("l")
                elif stat.S_ISDIR(info.st_mode):
                    child = os.open(name, DIRECTORY, dir_fd=fd)
                    try:
                        if mount_id(child) != allowed:
                            emit("m")
                            os.close(child)
                            continue
                        iterator = os.scandir(child)
                    except BaseException:
                        os.close(child)
                        raise
                    stack.append((child, path, iterator))
                    emit("d", display)
                elif stat.S_ISREG(info.st_mode):
                    emit("f", display, info.st_size)
            except (OSError, UnicodeError):
                emit("e")
    finally:
        for fd, _, entries in stack:
            entries.close()
            if fd != root_fd:
                os.close(fd)


def delete_tree(parent_fd, name, allowed, device):
    fd = os.open(name, DIRECTORY, dir_fd=parent_fd)
    try:
        check_mount(fd, allowed)
        with os.scandir(fd) as entries:
            for entry in entries:
                child = entry.stat(follow_symlinks=False)
                if child.st_dev != device:
                    raise ValueError("Внутри обнаружена точка монтирования.")
                if stat.S_ISDIR(child.st_mode):
                    delete_tree(fd, entry.name, allowed, device)
                else:
                    os.unlink(entry.name, dir_fd=fd)
    finally:
        os.close(fd)
    os.rmdir(name, dir_fd=parent_fd)


@contextlib.contextmanager
def trash_subdirectory(parent, name, allowed):
    try:
        os.mkdir(name, 0o700, dir_fd=parent)
    except FileExistsError:
        pass
    fd = os.open(name, DIRECTORY, dir_fd=parent)
    try:
        check_mount(fd, allowed)
        if os.fstat(fd).st_uid != os.getuid():
            raise ValueError("Папка корзины принадлежит другому пользователю.")
        yield fd
    finally:
        os.close(fd)


def move_to_trash(parent_fd, name, target, allowed):
    configured = os.environ.get("XDG_DATA_HOME", "")
    home = os.fsencode(os.path.expanduser("~"))
    data = os.fsencode(configured) if configured.startswith("/") else os.path.join(home, b".local/share")
    trash = os.path.join(data, b"Trash")
    if under(trash, target) or under(target, trash):
        raise ValueError("Выбранный путь пересекается с корзиной Linux.")

    with contextlib.ExitStack() as stack:
        try:
            data_fd = open_path(data)
        except FileNotFoundError:
            if not under(data, home):
                raise ValueError("Настроенная папка XDG_DATA_HOME не существует.") from None
            data_fd = open_path(home)
            stack.callback(os.close, data_fd)
            check_mount(data_fd, allowed)
            for component in parts(data)[len(parts(home)):]:
                data_fd = stack.enter_context(trash_subdirectory(data_fd, component, allowed))
        else:
            stack.callback(os.close, data_fd)
            check_mount(data_fd, allowed)

        trash_fd = stack.enter_context(trash_subdirectory(data_fd, b"Trash", allowed))
        files_fd = stack.enter_context(trash_subdirectory(trash_fd, b"files", allowed))
        info_fd = stack.enter_context(trash_subdirectory(trash_fd, b"info", allowed))
        token = uuid.uuid4().hex
        metadata = token + ".trashinfo"
        fd = os.open(metadata, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600, dir_fd=info_fd)
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                stream.write("[Trash Info]\nPath=" + urllib.parse.quote_from_bytes(target)
                             + "\nDeletionDate=" + datetime.datetime.now().strftime("%Y-%m-%dT%H:%M:%S") + "\n")
            os.rename(name, token, src_dir_fd=parent_fd, dst_dir_fd=files_fd)
        except BaseException:
            os.unlink(metadata, dir_fd=info_fd)
            raise


def remove(root_fd, root, target, allowed, mounts, permanent, is_directory):
    if target == root or not under(target, root):
        raise ValueError("Удаление корня сканирования запрещено.")
    if any(under(path, target) for path, _ in mounts.values()):
        raise ValueError("Выбранный элемент является точкой монтирования или содержит её.")

    components = parts(target)[len(parts(root)):]
    device = os.fstat(root_fd).st_dev
    fd = os.dup(root_fd)
    try:
        for name in components[:-1]:
            child = os.open(name, DIRECTORY, dir_fd=fd)
            os.close(fd)
            fd = child
            check_mount(fd, allowed)
        name = components[-1]
        entry = os.stat(name, dir_fd=fd, follow_symlinks=False)
        if entry.st_dev != device or not (stat.S_ISDIR(entry.st_mode) or stat.S_ISREG(entry.st_mode)):
            raise ValueError("Элемент изменился или находится в другой файловой системе.")
        if is_directory != stat.S_ISDIR(entry.st_mode):
            raise ValueError("Тип элемента изменился после сканирования.")
        if not permanent:
            move_to_trash(fd, name, target, allowed)
        elif stat.S_ISDIR(entry.st_mode):
            delete_tree(fd, name, allowed, device)
        else:
            os.unlink(name, dir_fd=fd)
    finally:
        os.close(fd)


def main():
    operation, raw_root, *arguments = sys.argv[1:]
    root = os.fsencode(raw_root)
    fd = open_path(root)
    try:
        mounts = mount_table()
        allowed = native_mount(fd, mounts)
        if operation == "scan":
            excluded = {path for key, (path, _) in mounts.items() if key != allowed and path != root}
            walk(fd, root, allowed, excluded)

        elif operation == "batch":
            for index, request in enumerate(json.load(sys.stdin)):
                try:
                    path = os.fsencode(request["Path"])
                    remove(fd, root, path, allowed, mount_table(), arguments[0] == "delete", request["IsDirectory"])
                except (OSError, ValueError, RecursionError) as error:
                    emit("r", index, str(error))
                else:
                    emit("r", index, None)
                sys.stdout.flush()
            report_volume(fd)
        else:
            raise ValueError("Неизвестная операция WSL.")
        emit("z")
    finally:
        os.close(fd)


try:
    main()
except BrokenPipeError:
    os._exit(1)
except (OSError, ValueError, RecursionError) as error:
    emit("x", str(error))
    sys.exit(1)
