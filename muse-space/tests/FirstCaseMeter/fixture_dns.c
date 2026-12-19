/* Local integration fixture: resolve only our synthetic alias to loopback in this child. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <netdb.h>
#include <string.h>

int getaddrinfo(const char *node, const char *service, const struct addrinfo *hints, struct addrinfo **res)
{
    typedef int (*resolve)(const char *, const char *, const struct addrinfo *, struct addrinfo **);
    resolve next = (resolve)dlsym(RTLD_NEXT, "getaddrinfo");
    if (next == NULL) return EAI_SYSTEM;
    if (node != NULL && strcmp(node, "muse-firstcase-pg-tls") == 0)
        node = "127.0.0.1";
    return next(node, service, hints, res);
}
