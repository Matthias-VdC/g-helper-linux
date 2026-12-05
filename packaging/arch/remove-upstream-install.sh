#!/usr/bin/env bash
# Remove files that upstream g-helper-linux installed from its own app or its
# install.sh, so pacman can install this package. Run as root, once, before
# `makepkg -si`. GPU mode state (/etc/ghelper/backend, pending/persistent
# mode, the Eco modprobe and udev blocks) is left alone: the packaged
# gpu-helper reads it.
set -u
[[ $EUID -eq 0 ]] || { echo "Run as root: sudo $0" >&2; exit 1; }

systemctl disable ghelper-gpu-boot.service 2>/dev/null

paths=(
    /usr/local/bin/ghelper
    /usr/local/lib/ghelper
    /opt/ghelper
    /etc/ghelper/gpu-helper
    /etc/ghelper/ryzenadj
    /etc/systemd/system/ghelper-gpu-boot.service
    /etc/udev/rules.d/90-ghelper.rules
    /etc/sudoers.d/zz-ghelper-gpu
    /etc/sudoers.d/ghelper-gpu
    /etc/modules-load.d/ghelper.conf
    /etc/modules-load.d/ghelper-lenovo.conf
    /etc/atomic-update.conf.d/ghelper.conf
    /usr/share/applications/ghelper.desktop
    /usr/share/icons/hicolor/256x256/apps/ghelper.png
    /usr/share/icons/hicolor/64x64/apps/ghelper.png
    /usr/share/icons/hicolor/64x64/apps/ghelper.ico
)
for p in "${paths[@]}"; do
    # Only remove what pacman does not own.
    if [[ -e "$p" || -L "$p" ]] && ! pacman -Qo "$p" &>/dev/null; then
        rm -rf -- "$p" && echo "removed $p"
    fi
done

systemctl daemon-reload 2>/dev/null
udevadm control --reload-rules 2>/dev/null
echo "Done. Your settings in ~/.config/ghelper are kept."
