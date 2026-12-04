import AudioToolbox
import CoreAudio
import Foundation

/// 「采集设备」输入源：把一块声卡 / 麦克风 / 虚拟声卡的输入当作分发源。
///
/// macOS 没有 Windows 的「采集设备」菜单，但对多路分发来说它是刚需：
/// 直播机、调音台、USB 声卡的光纤输入都只能从这里进来。
///
/// 实现用 AUHAL 的输入侧（`kAudioUnitSubType_HALOutput` + EnableIO(1)）：
///   1. 打开 element 1 的输入、关掉 element 0 的输出；
///   2. 把 `CurrentDevice` 绑到指定设备；
///   3. 客户端格式设成 float32 非交错，声道数与设备一致；
///   4. 输入回调里 `AudioUnitRender` 拿数据，再下混成交错立体声推给引擎。
///
/// 采样率用设备标称值，下游每路仍各自做重采样与漂移补偿，和文件 / 系统声音两条路径一致。
final class AudioDeviceSource {

    let device: AudioDevice
    private(set) var sampleRate: Double = 48_000
    private(set) var channelCount: Int = 2
    private(set) var isRunning = false

    var onBuffer: ((UnsafePointer<Float>, Int) -> Void)?

    private var unit: AudioUnit?
    private let scratchFrames = 4_096
    private let scratch: UnsafeMutablePointer<Float>
    private var renderList: UnsafeMutableAudioBufferListPointer?
    private var renderListRaw: UnsafeMutableRawPointer?
    private var renderData: [UnsafeMutableRawPointer] = []

    private static let inputProc: AURenderCallback = { reference, flags, timestamp, bus, frameCount, _ in
        let source = Unmanaged<AudioDeviceSource>.fromOpaque(reference).takeUnretainedValue()
        return source.capture(flags: flags, timestamp: timestamp, bus: bus, frames: Int(frameCount))
    }

    init(device: AudioDevice) throws {
        self.device = device
        scratch = UnsafeMutablePointer<Float>.allocate(capacity: scratchFrames * 2)
        scratch.initialize(repeating: 0, count: scratchFrames * 2)

        do {
            try prepare()
        } catch {
            scratch.deinitialize(count: scratchFrames * 2)
            scratch.deallocate()
            throw error
        }
    }

    deinit {
        stop()
        releaseRenderList()
        scratch.deinitialize(count: scratchFrames * 2)
        scratch.deallocate()
    }

    // MARK: - 生命周期

    private func prepare() throws {
        var description = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )

        guard let component = AudioComponentFindNext(nil, &description) else {
            throw AudioError.componentNotFound
        }

        var instance: AudioUnit?
        var status = AudioComponentInstanceNew(component, &instance)
        guard status == noErr, let unit = instance else {
            throw AudioError.setupFailed("创建采集单元失败（\(status)）")
        }

        // 打开输入、关闭输出：不关输出的话 HAL 会把它当成一个播放单元，
        // 绑定纯输入设备时会在初始化阶段报格式错误。
        var enableInput: UInt32 = 1
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Input,
            1,
            &enableInput,
            UInt32(MemoryLayout<UInt32>.size)
        )

        guard status == noErr else {
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("打开采集输入失败（\(status)）")
        }

        var disableOutput: UInt32 = 0
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Output,
            0,
            &disableOutput,
            UInt32(MemoryLayout<UInt32>.size)
        )

        guard status == noErr else {
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("关闭采集单元输出失败（\(status)）")
        }

        var deviceID = device.id
        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &deviceID,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )

        guard status == noErr else {
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("绑定采集设备失败（\(status)）")
        }

        // 硬件侧输入格式：采样率与声道数都按设备实际值，
        // AUHAL 不做采样率转换，客户端格式必须与之一致。
        var hardwareFormat = AudioStreamBasicDescription()
        var formatSize = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        status = AudioUnitGetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Input,
            1,
            &hardwareFormat,
            &formatSize
        )

        let rate = hardwareFormat.mSampleRate > 0 ? hardwareFormat.mSampleRate : device.sampleRate
        sampleRate = rate > 0 ? rate : 48_000
        channelCount = max(1, Int(hardwareFormat.mChannelsPerFrame))
        if channelCount == 0 { channelCount = 1 }

        dcLog("device input: \(device.name) \(sampleRate) Hz / \(channelCount) ch / flags \(hardwareFormat.mFormatFlags)")

        var clientFormat = AudioStreamBasicDescription(
            mSampleRate: sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked | kAudioFormatFlagIsNonInterleaved,
            mBytesPerPacket: 4,
            mFramesPerPacket: 1,
            mBytesPerFrame: 4,
            mChannelsPerFrame: UInt32(channelCount),
            mBitsPerChannel: 32,
            mReserved: 0
        )

        status = AudioUnitSetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Output,
            1,
            &clientFormat,
            UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        )

        guard status == noErr else {
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("设置采集格式失败（\(status)）")
        }

        var maximumFrames = UInt32(scratchFrames)
        AudioUnitSetProperty(
            unit,
            kAudioUnitProperty_MaximumFramesPerSlice,
            kAudioUnitScope_Global,
            0,
            &maximumFrames,
            UInt32(MemoryLayout<UInt32>.size)
        )

        // 输入回调必须自己准备一块 AudioBufferList，HAL 会往里填非交错数据。
        makeRenderList(channels: channelCount)

        var callback = AURenderCallbackStruct(
            inputProc: Self.inputProc,
            inputProcRefCon: Unmanaged.passUnretained(self).toOpaque()
        )

        status = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_SetInputCallback,
            kAudioUnitScope_Global,
            0,
            &callback,
            UInt32(MemoryLayout<AURenderCallbackStruct>.size)
        )

        guard status == noErr else {
            releaseRenderList()
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("安装采集回调失败（\(status)）")
        }

        status = AudioUnitInitialize(unit)
        guard status == noErr else {
            releaseRenderList()
            AudioComponentInstanceDispose(unit)
            throw AudioError.setupFailed("初始化采集单元失败（\(status)）")
        }

        self.unit = unit
    }

    func start() throws {
        guard let unit else {
            throw AudioError.setupFailed("采集单元尚未准备好")
        }

        guard !isRunning else { return }

        let status = AudioOutputUnitStart(unit)
        guard status == noErr else {
            throw AudioError.setupFailed("启动采集失败（\(status)）")
        }

        isRunning = true
    }

    func stop() {
        isRunning = false

        guard let unit else { return }
        AudioOutputUnitStop(unit)
        AudioUnitUninitialize(unit)
        AudioComponentInstanceDispose(unit)
        self.unit = nil
    }

    // MARK: - 采集

    private func capture(
        flags: UnsafeMutablePointer<AudioUnitRenderActionFlags>,
        timestamp: UnsafePointer<AudioTimeStamp>,
        bus: UInt32,
        frames: Int
    ) -> OSStatus {
        guard let unit, let renderList, frames > 0, frames <= scratchFrames else {
            return noErr
        }

        let status = AudioUnitRender(
            unit,
            flags,
            timestamp,
            bus,
            UInt32(frames),
            renderList.unsafeMutablePointer
        )

        guard status == noErr else {
            return status
        }

        let channelData = renderList
        guard channelData.count > 0 else { return noErr }

        for frame in 0..<frames {
            let left: Float

            if let raw = channelData[0].mData {
                left = raw.assumingMemoryBound(to: Float.self)[frame]
            } else {
                left = 0
            }

            var right = left
            if channelData.count > 1, let raw = channelData[1].mData {
                right = raw.assumingMemoryBound(to: Float.self)[frame]
            }

            scratch[frame * 2] = left
            scratch[frame * 2 + 1] = right
        }

        onBuffer?(scratch, frames)
        return noErr
    }

    // MARK: - 缓冲

    private func makeRenderList(channels: Int) {
        releaseRenderList()

        // 和 AudioDevices.channelCount 一样，按确切字节数自己分配：
        // `AudioBufferList.allocate(maximumBuffers:)` 在 HAL 实际写入的缓冲区数量
        // 与它反推的不一致时会触发运行时断言（本机实测），输入侧不能用。
        let byteCount = MemoryLayout<AudioBufferList>.size
            + max(0, channels - 1) * MemoryLayout<AudioBuffer>.size
        let raw = UnsafeMutableRawPointer.allocate(
            byteCount: byteCount,
            alignment: MemoryLayout<AudioBufferList>.alignment
        )

        let list = raw.assumingMemoryBound(to: AudioBufferList.self)
        list.pointee.mNumberBuffers = UInt32(channels)

        let buffers = UnsafeMutableAudioBufferListPointer(list)

        for index in 0..<channels {
            let dataByteCount = scratchFrames * MemoryLayout<Float>.size
            let data = UnsafeMutableRawPointer.allocate(byteCount: dataByteCount, alignment: 16)
            renderData.append(data)

            buffers[index] = AudioBuffer(
                mNumberChannels: 1,
                mDataByteSize: UInt32(dataByteCount),
                mData: data
            )
        }

        renderListRaw = raw
        renderList = buffers
    }

    private func releaseRenderList() {
        for pointer in renderData {
            pointer.deallocate()
        }
        renderData.removeAll()

        renderListRaw?.deallocate()
        renderListRaw = nil
        renderList = nil
    }
}
