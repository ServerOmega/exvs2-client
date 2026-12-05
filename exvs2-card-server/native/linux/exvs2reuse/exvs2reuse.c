/* exvs2reuse: a tiny LD_PRELOAD shim for the Wine / Proton processes that run a cab on Linux.
 *
 * Wine's server pins a UDP socket to its network device (SO_BINDTODEVICE) when a program binds a specific local IP.
 * Linux then refuses a second socket on the same UDP port from the same device unless both set SO_REUSEADDR, which
 * Windows lets a cab and an LM on the same PC do (discovery on UDP 49000, session on 48000). Without this, the cab
 * shows 21-01 (Live Monitor disconnect) on every launch while the stand-in LM runs on the same PC.
 *
 * This sets SO_REUSEADDR next to every SO_BINDTODEVICE and does nothing else. It contains no game data.
 * Build: tools/linux/build-shim.sh (cc -shared -fPIC -O2 -o libexvs2reuse.so exvs2reuse.c -ldl). GPL-3.0 like the Client.
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <sys/socket.h>

static int (*real_setsockopt)(int, int, int, const void *, socklen_t);

int setsockopt(int fd, int level, int name, const void *val, socklen_t len)
{
    if (!real_setsockopt) real_setsockopt = dlsym(RTLD_NEXT, "setsockopt");
    if (level == SOL_SOCKET && name == SO_BINDTODEVICE) {
        int one = 1;
        real_setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    }
    return real_setsockopt(fd, level, name, val, len);
}
