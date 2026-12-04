import DuoCastRing
import Foundation

/// 交错立体声（L,R,L,R…）float32 环形缓冲。
///
/// 写入端：文件泵线程 / 采集线程；读取端：CoreAudio 渲染线程。
///
/// v0.2 起底层换成 C11 原子实现的单生产者 / 单消费者环：
/// 写端整块写完再用 release 语义发布 `written`，读端 acquire 一次快照，
/// 两端都不加锁——渲染线程不再可能被采集线程的锁挡住，也就不会因为
/// 「界面线程恰好抢到锁」而在回调里抖动甚至欠载。
///
/// 容量仍是 2 秒：写满/读空的概率靠容量压到可忽略，而不是靠加锁。
final class StereoRing {

    struct ReadResult {
        var endPosition: Double
        var underrunFrames: Int
    }

    private let ring: OpaquePointer

    init(capacityFrames: Int) {
        let requested = UInt32(max(2, min(capacityFrames, Int(UInt32.max))))

        guard let created = dc_ring_create(requested) else {
            fatalError("无法分配 \(capacityFrames) 帧的环形缓冲")
        }

        ring = created
    }

    deinit {
        dc_ring_destroy(ring)
    }

    var totalWritten: Int64 {
        Int64(bitPattern: dc_ring_written(ring))
    }

    func reset() {
        dc_ring_reset(ring)
    }

    func write(_ samples: [Float], frames: Int) {
        guard frames > 0 else { return }

        samples.withUnsafeBufferPointer { pointer in
            guard let base = pointer.baseAddress else { return }
            self.write(base, frames: frames)
        }
    }

    func write(_ samples: UnsafePointer<Float>, frames: Int) {
        guard frames > 0 else { return }
        dc_ring_write(ring, samples, UInt32(frames))
    }

    /// 从 start（帧，可为小数）开始按 step 步进读取，线性插值。
    /// step 同时承担两件事：写入/读取采样率不同时的重采样，以及时钟漂移修正。
    func readInterpolated(
        start: Double,
        step: Double,
        into output: UnsafeMutablePointer<Float>,
        frames: Int
    ) -> ReadResult {
        guard frames > 0 else {
            return ReadResult(endPosition: start, underrunFrames: 0)
        }

        let result = dc_ring_read(ring, start, step, output, UInt32(frames))

        return ReadResult(
            endPosition: result.end_position,
            underrunFrames: Int(result.underrun_frames)
        )
    }
}
