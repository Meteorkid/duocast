#include "DuoCastRing.h"

#include <math.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

struct DCRing {
    float *buffer;      // capacity * 2 个 float，交错 L/R
    uint32_t capacity;  // 2 的幂
    uint32_t mask;
    _Atomic uint64_t written;
};

DCRing *dc_ring_create(uint32_t capacity_frames) {
    if (capacity_frames < 2) {
        capacity_frames = 2;
    }

    uint32_t capacity = 1;
    while (capacity < capacity_frames) {
        capacity <<= 1;
    }

    DCRing *ring = (DCRing *)calloc(1, sizeof(DCRing));
    if (ring == NULL) {
        return NULL;
    }

    ring->buffer = (float *)calloc((size_t)capacity * 2, sizeof(float));
    if (ring->buffer == NULL) {
        free(ring);
        return NULL;
    }

    ring->capacity = capacity;
    ring->mask = capacity - 1;
    atomic_store_explicit(&ring->written, 0, memory_order_relaxed);
    return ring;
}

void dc_ring_destroy(DCRing *ring) {
    if (ring == NULL) {
        return;
    }

    free(ring->buffer);
    free(ring);
}

void dc_ring_reset(DCRing *ring) {
    if (ring == NULL) {
        return;
    }

    memset(ring->buffer, 0, (size_t)ring->capacity * 2 * sizeof(float));
    atomic_store_explicit(&ring->written, 0, memory_order_release);
}

void dc_ring_write(DCRing *ring, const float *interleaved, uint32_t frames) {
    if (ring == NULL || interleaved == NULL || frames == 0) {
        return;
    }

    uint64_t written = atomic_load_explicit(&ring->written, memory_order_relaxed);

    uint32_t offset = 0;
    uint32_t count = frames;

    // 一次写入超过整个容量时只保留最后 capacity 帧：旧数据反正会被覆盖。
    if (count > ring->capacity) {
        offset = count - ring->capacity;
        count = ring->capacity;
    }

    for (uint32_t frame = 0; frame < count; frame++) {
        uint32_t slot = (uint32_t)((written + frame) & ring->mask);
        ring->buffer[slot * 2] = interleaved[(offset + frame) * 2];
        ring->buffer[slot * 2 + 1] = interleaved[(offset + frame) * 2 + 1];
    }

    atomic_store_explicit(&ring->written, written + count, memory_order_release);
}

uint64_t dc_ring_written(DCRing *ring) {
    if (ring == NULL) {
        return 0;
    }

    return atomic_load_explicit(&ring->written, memory_order_acquire);
}

DCReadResult dc_ring_read(DCRing *ring,
                          double start,
                          double step,
                          float *output,
                          uint32_t frames) {
    DCReadResult result;
    result.end_position = start;
    result.underrun_frames = 0;

    if (ring == NULL || output == NULL || frames == 0) {
        return result;
    }

    // 只读一次写指针：读的过程中写端继续前进是安全的，我们只消费这个快照之前的帧。
    uint64_t written = atomic_load_explicit(&ring->written, memory_order_acquire);
    int64_t last_valid = (int64_t)written - 1;
    int64_t oldest_valid = (int64_t)written - (int64_t)ring->capacity;
    double position = start;

    for (uint32_t frame = 0; frame < frames; frame++) {
        int64_t base = (int64_t)floor(position);
        float fraction = (float)(position - (double)base);

        if (base > last_valid || base < oldest_valid) {
            output[frame * 2] = 0.0f;
            output[frame * 2 + 1] = 0.0f;
            result.underrun_frames += 1;
        } else {
            uint32_t first = (uint32_t)(base & (int64_t)ring->mask);
            float left0 = ring->buffer[first * 2];
            float right0 = ring->buffer[first * 2 + 1];

            // 最后一帧没有「下一帧」可插值：直接取当前帧，不算欠载。
            if (base == last_valid || fraction <= 0.0f) {
                output[frame * 2] = left0;
                output[frame * 2 + 1] = right0;
            } else {
                uint32_t second = (uint32_t)((base + 1) & (int64_t)ring->mask);
                float left1 = ring->buffer[second * 2];
                float right1 = ring->buffer[second * 2 + 1];

                output[frame * 2] = left0 + (left1 - left0) * fraction;
                output[frame * 2 + 1] = right0 + (right1 - right0) * fraction;
            }
        }

        position += step;
    }

    result.end_position = position;
    return result;
}
