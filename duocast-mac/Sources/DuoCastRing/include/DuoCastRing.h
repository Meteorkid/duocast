#ifndef DUOCAST_RING_H
#define DUOCAST_RING_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/// 单生产者 / 单消费者（SPSC）交错立体声环形缓冲。
///
/// 写端是采集/文件泵线程，读端是 CoreAudio 渲染线程，两边都不加锁：
/// 写端把整块数据写完，再用 release 语义发布新的 written；
/// 读端用 acquire 语义读一次 written，只会看到已经写完的帧。
typedef struct DCRing DCRing;

typedef struct {
    double end_position;
    uint32_t underrun_frames;
} DCReadResult;

DCRing *dc_ring_create(uint32_t capacity_frames);
void dc_ring_destroy(DCRing *ring);

/// 只在两端都停下时调用；运行中复位会让读端看到零散的旧数据。
void dc_ring_reset(DCRing *ring);

void dc_ring_write(DCRing *ring, const float *interleaved, uint32_t frames);
uint64_t dc_ring_written(DCRing *ring);

/// 从 start（帧，可为小数）按 step 步进读取，线性插值。
/// step 同时承担重采样与时钟漂移修正。
DCReadResult dc_ring_read(DCRing *ring,
                          double start,
                          double step,
                          float *output,
                          uint32_t frames);

#ifdef __cplusplus
}
#endif

#endif
