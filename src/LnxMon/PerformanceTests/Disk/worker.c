#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <time.h>
#include <unistd.h>

enum { block_size = 1024 * 1024, page_size = 4096 };

static int failed(const char *operation, int direct)
{
    const int error = errno;
    if (direct && (error == EINVAL || error == EOPNOTSUPP || error == ENOSYS))
        fprintf(stderr, "The selected filesystem does not support this direct I/O test. Choose another folder.\n");
    else
        fprintf(stderr, "%s: %s\n", operation, strerror(error));
    return 1;
}

static uint64_t timestamp(void)
{
    struct timespec time;
    if (clock_gettime(CLOCK_MONOTONIC, &time) != 0)
        exit(failed("Read monotonic clock", 0));
    return (uint64_t)time.tv_sec * UINT64_C(1000000000) + (uint64_t)time.tv_nsec;
}

enum { sample_blocks = 16 };

static void report_sample(char phase, int blocks, uint64_t elapsed, uint64_t *previous)
{
    const uint64_t interval = elapsed - *previous;
    if (!interval) return;
    printf("%c\t%.9f\t%.6f\n", phase, elapsed / 1e9, (double)blocks * block_size * 1000 / interval);
    fflush(stdout);
    *previous = elapsed;
}

int main(int argc, char **argv)
{
    if (argc != 2 || (strcmp(argv[1], "256") && strcmp(argv[1], "1024") && strcmp(argv[1], "2048")))
        return 2;
    const int blocks = atoi(argv[1]);
    const pid_t parent = getppid();
    if (prctl(PR_SET_PDEATHSIG, SIGKILL) < 0) return failed("Set worker parent lifetime", 0);
    if (parent == 1 || getppid() != parent) return 1;

    // Never follow or replace an existing entry. Remove the name before starting any transfers.
    const int file = open("test.bin", O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC | O_DIRECT, 0600);
    if (file < 0) return failed("Open direct test file", 1);
    if (unlink("test.bin") < 0) return failed("Unlink direct test file", 0);

    void *buffer;
    const int allocation = posix_memalign(&buffer, 64 * 1024, block_size);
    if (allocation != 0)
    {
        errno = allocation;
        return failed("Allocate aligned I/O buffer", 0);
    }
    uint64_t *data = buffer;
    uint64_t random = timestamp() | 1;
    for (size_t word = 0; word < block_size / sizeof(*data); ++word)
    {
        random ^= random << 13;
        random ^= random >> 7;
        data[word] = random ^= random << 17;
    }

    uint64_t write_ns = 0, previous_write = 0;
    for (int block = 0; block < blocks; ++block)
    {
        // Distinguish every 4 KiB page without timing buffer preparation.
        for (int page = 0; page < block_size / page_size; ++page)
            data[page * page_size / sizeof(*data)] = random + (uint64_t)block * (block_size / page_size) + (uint64_t)page;
        const uint64_t start = timestamp();
        const ssize_t written = pwrite(file, buffer, block_size, (off_t)block * block_size);
        write_ns += timestamp() - start;
        if (written != block_size)
        {
            if (written >= 0) errno = EIO;
            return failed("Write direct test file", 1);
        }
        if ((block + 1) % sample_blocks == 0 && block + 1 < blocks)
            report_sample('W', sample_blocks, write_ns, &previous_write);
    }

    const uint64_t flush_start = timestamp();
    int flushed;
    do { flushed = fdatasync(file); } while (flushed < 0 && errno == EINTR);
    if (flushed < 0) return failed("Flush direct test file", 0);
    write_ns += timestamp() - flush_start;
    report_sample('W', sample_blocks, write_ns, &previous_write);

    uint64_t read_ns = 0, previous_read = 0;
    for (int block = 0; block < blocks; ++block)
    {
        const uint64_t start = timestamp();
        const ssize_t received = pread(file, buffer, block_size, (off_t)block * block_size);
        read_ns += timestamp() - start;
        if (received != block_size)
        {
            if (received >= 0) errno = EIO;
            return failed("Read direct test file", 1);
        }
        if ((block + 1) % sample_blocks == 0)
            report_sample('R', sample_blocks, read_ns, &previous_read);
    }
    if (close(file) < 0) return failed("Close direct test file", 0);
    free(buffer);
    const double bytes = (double)blocks * block_size;
    printf("%.6f\t%.6f\n", bytes * 1000 / (double)write_ns, bytes * 1000 / (double)read_ns);
    return 0;
}
