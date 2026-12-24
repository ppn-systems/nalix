// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

// Counts the socket calls of the client process for the loopback rows (Linux). Not part of the build:
//   gcc -O2 -shared -fPIC SocketCalls.c -o /tmp/libsocketcalls.so -ldl
//   LD_PRELOAD=/tmp/libsocketcalls.so dotnet Nalix.SDK.Benchmarks.dll loopback send
// Without it the benchmark prints "-" for the two figures. Only calls that moved bytes count.

#define _GNU_SOURCE
#include <dlfcn.h>
#include <sys/socket.h>
#include <sys/types.h>

static long long s_writes;
static long long s_reads;

long long nalix_socket_writes(void) { return __atomic_load_n(&s_writes, __ATOMIC_RELAXED); }
long long nalix_socket_reads(void) { return __atomic_load_n(&s_reads, __ATOMIC_RELAXED); }

#define COUNTED(counter, name, params, args)                                        \
    ssize_t name params                                                             \
    {                                                                               \
        static ssize_t(*real) params;                                               \
        if (!real)                                                                  \
        {                                                                           \
            real = (ssize_t(*) params)dlsym(RTLD_NEXT, #name);                      \
        }                                                                           \
        ssize_t result = real args;                                                 \
        if (result > 0)                                                             \
        {                                                                           \
            __atomic_fetch_add(&counter, 1, __ATOMIC_RELAXED);                      \
        }                                                                           \
        return result;                                                              \
    }

COUNTED(s_writes, send, (int fd, const void* buffer, size_t length, int flags), (fd, buffer, length, flags))
COUNTED(s_writes, sendto, (int fd, const void* buffer, size_t length, int flags, const struct sockaddr* address, socklen_t size),
    (fd, buffer, length, flags, address, size))
COUNTED(s_writes, sendmsg, (int fd, const struct msghdr* message, int flags), (fd, message, flags))
COUNTED(s_reads, recv, (int fd, void* buffer, size_t length, int flags), (fd, buffer, length, flags))
COUNTED(s_reads, recvfrom, (int fd, void* buffer, size_t length, int flags, struct sockaddr* address, socklen_t* size),
    (fd, buffer, length, flags, address, size))
COUNTED(s_reads, recvmsg, (int fd, struct msghdr* message, int flags), (fd, message, flags))
