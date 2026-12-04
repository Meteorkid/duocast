import XCTest

@testable import DuoCast

/// 无锁环形缓冲的行为测试。
///
/// 并发正确性靠 C 侧 atomic 的 acquire/release 语义保证，这里覆盖读端接口：
/// 正常读取、读空、跨容量回绕、线性插值。CI 上 `swift test` 会跑这一组。
final class StereoRingTests: XCTestCase {

    func testReadsWrittenFrames() {
        let ring = StereoRing(capacityFrames: 16)

        let input: [Float] = [0, 0.5, 1, 1.5, 2, 2.5, 3, 3.5]
        ring.write(input, frames: 4)

        XCTAssertEqual(ring.totalWritten, 4)

        var output = [Float](repeating: 0, count: 8)
        let result = ring.readInterpolated(start: 0, step: 1, into: &output, frames: 4)

        XCTAssertEqual(result.underrunFrames, 0)
        XCTAssertEqual(result.endPosition, 4, accuracy: 1e-9)

        for index in 0..<8 {
            XCTAssertEqual(output[index], input[index], accuracy: 1e-5)
        }
    }

    func testReadingPastWrittenFramesCountsUnderrun() {
        let ring = StereoRing(capacityFrames: 16)
        ring.write([0, 0, 1, 1], frames: 2)

        var output = [Float](repeating: 9, count: 8)
        let result = ring.readInterpolated(start: 0, step: 1, into: &output, frames: 4)

        XCTAssertEqual(result.underrunFrames, 2)
        XCTAssertEqual(output[0], 0, accuracy: 1e-5)
        XCTAssertEqual(output[1], 0, accuracy: 1e-5)
        XCTAssertEqual(output[4], 0, accuracy: 1e-5)
    }

    func testWrapsAroundCapacity() {
        let ring = StereoRing(capacityFrames: 4)

        // 写 6 帧，容量 4：只保留最后 4 帧。
        var input: [Float] = []
        for index in 0..<6 {
            input.append(Float(index))
            input.append(Float(index) + 0.25)
        }
        ring.write(input, frames: 6)

        XCTAssertEqual(ring.totalWritten, 4)

        var output = [Float](repeating: 0, count: 8)
        let result = ring.readInterpolated(start: 0, step: 1, into: &output, frames: 4)

        XCTAssertEqual(result.underrunFrames, 0)
        XCTAssertEqual(output[0], 2, accuracy: 1e-5)
        XCTAssertEqual(output[1], 2.25, accuracy: 1e-5)
        XCTAssertEqual(output[6], 5, accuracy: 1e-5)
        XCTAssertEqual(output[7], 5.25, accuracy: 1e-5)
    }

    func testInterpolatesFractionalPositions() {
        let ring = StereoRing(capacityFrames: 8)
        ring.write([0, 10, 2, 12], frames: 2)

        var output = [Float](repeating: 0, count: 4)
        let result = ring.readInterpolated(start: 0, step: 0.5, into: &output, frames: 2)

        XCTAssertEqual(result.underrunFrames, 0)
        XCTAssertEqual(result.endPosition, 1, accuracy: 1e-9)
        XCTAssertEqual(output[0], 0, accuracy: 1e-5)
        XCTAssertEqual(output[1], 10, accuracy: 1e-5)
        XCTAssertEqual(output[2], 1, accuracy: 1e-5)
        XCTAssertEqual(output[3], 11, accuracy: 1e-5)
    }

    func testResetEmptiesBuffer() {
        let ring = StereoRing(capacityFrames: 8)
        ring.write([1, 1, 2, 2], frames: 2)
        XCTAssertEqual(ring.totalWritten, 2)

        ring.reset()
        XCTAssertEqual(ring.totalWritten, 0)

        var output = [Float](repeating: 0, count: 2)
        let result = ring.readInterpolated(start: 0, step: 1, into: &output, frames: 1)
        XCTAssertEqual(result.underrunFrames, 1)
    }
}
