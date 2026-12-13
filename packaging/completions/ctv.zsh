#compdef ctv

_ctv() {
    _arguments \
        '(-h --help)'{-h,--help}'[Show CLI help]' \
        '(-v --version)'{-v,--version}'[Show ctv version]'
}

_ctv "$@"
