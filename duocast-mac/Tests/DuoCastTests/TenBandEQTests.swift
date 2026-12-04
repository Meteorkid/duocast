import XCTest

@testable import DuoCast

/// 10 段均衡的数值行为：预设与 Windows 版对齐、增益限幅、复位、静音输入不产生噪声。
final class TenBandEQTests: XCTestCase {

    func testPresetsMatchWindowsValues() {
        XCTAssertEqual(TenBandEQ.presets.count, 4)
        XCTAssertEqual(TenBandEQ.presets.map(\.name), ["平直", "低频", "人声", "高频"])

        for preset in TenBandEQ.presets {
            XCTAssertEqual(preset.gains.count, TenBandEQ.bandCount, "预设「\(preset.name)」段数不对")
        }

        XCTAssertEqual(TenBandEQ.presets[1].gains[0], 6, accuracy: 1e-9)
        XCTAssertEqual(TenBandEQ.presets[1].gains[1], 5, accuracy: 1e-9)
        XCTAssertEqual(TenBandEQ.presets[2].gains[4], 1, accuracy: 1e-9)
        XCTAssertEqual(TenBandEQ.presets[3].gains[9], 5, accuracy: 1e-9)
    }

    func testGainIsClampedAndReset() {
        let eq = TenBandEQ()
        eq.prepare(sampleRate: 48_000)

        eq.setGain(99, at: 0)
        XCTAssertEqual(eq.gain(at: 0), Float(TenBandEQ.maxGainDb), accuracy: 0.01)
        XCTAssertFalse(eq.isFlat())

        eq.setGain(-99, at: 1)
        XCTAssertEqual(eq.gain(at: 1), Float(TenBandEQ.minGainDb), accuracy: 0.01)

        eq.reset()
        XCTAssertTrue(eq.isFlat())
    }

    func testSilenceStaysSilentAfterProcessing() {
        let eq = TenBandEQ()
        eq.prepare(sampleRate: 48_000)
        eq.setGains([6, 5, 3, 1, 0, 0, 0, 0, 0, 0])

        var buffer = [Float](repeating: 0, count: 512)
        buffer.withUnsafeMutableBufferPointer { pointer in
            guard let base = pointer.baseAddress else { return }
            eq.process(base, frames: 256)
        }

        XCTAssertTrue(buffer.allSatisfy { $0 == 0 }, "静音输入经 EQ 后不应产生噪声")
    }

    func testBypassLeavesSamplesUntouched() {
        let eq = TenBandEQ()
        eq.prepare(sampleRate: 48_000)
        eq.enabled = false

        var buffer: [Float] = [0.5, -0.5, 0.25, -0.25]
        let original = buffer

        buffer.withUnsafeMutableBufferPointer { pointer in
            guard let base = pointer.baseAddress else { return }
            eq.process(base, frames: 2)
        }

        XCTAssertEqual(buffer, original)
    }
}
