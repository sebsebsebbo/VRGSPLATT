// VRGSPLATT macOS: MP4 export with AVFoundation (H.264, Apple's hardware encoder). The Windows app does the same with
// Media Foundation (desktop/VRGSplattWindows/MfVideoWriter.cs). The page renders each frame and POSTs it as raw RGB24 to /video/frame (unchanged); each frame is
// converted to BGRA and appended at frame index / fps. No external tools, no GPL encoder.
import AVFoundation
import CoreVideo
import Foundation

final class VideoWriter {
    struct Failure: LocalizedError {
        let message: String
        init(_ m: String) { message = m }
        var errorDescription: String? { message }
    }

    let url: URL
    let width: Int, height: Int, fps: Int32
    private let writer: AVAssetWriter
    private let input: AVAssetWriterInput
    private let adaptor: AVAssetWriterInputPixelBufferAdaptor
    private var frame: Int64 = 0
    private let lock = NSLock()

    init(url: URL, width: Int, height: Int, fps: Int) throws {
        guard width > 0, height > 0, width % 2 == 0, height % 2 == 0, fps > 0 else {
            throw Failure("Unsupported video size \(width)×\(height) at \(fps) fps.")
        }
        self.url = url; self.width = width; self.height = height; self.fps = Int32(fps)
        try? FileManager.default.removeItem(at: url)
        writer = try AVAssetWriter(outputURL: url, fileType: .mp4)
        writer.shouldOptimizeForNetworkUse = true   // index at the front, so players start at once
        // high quality, close to the Windows app's libx264 CRF 17: about 0.25 bits per pixel per frame
        let bitrate = max(4_000_000, Int(Double(width * height * fps) * 0.25))
        input = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.h264,
            AVVideoWidthKey: width,
            AVVideoHeightKey: height,
            AVVideoCompressionPropertiesKey: [
                AVVideoAverageBitRateKey: bitrate,
                AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel,
                AVVideoMaxKeyFrameIntervalKey: fps * 2,
                AVVideoAllowFrameReorderingKey: true,
            ],
            AVVideoColorPropertiesKey: [
                AVVideoColorPrimariesKey: AVVideoColorPrimaries_ITU_R_709_2,
                AVVideoTransferFunctionKey: AVVideoTransferFunction_ITU_R_709_2,
                AVVideoYCbCrMatrixKey: AVVideoYCbCrMatrix_ITU_R_709_2,
            ],
        ])
        input.expectsMediaDataInRealTime = false
        adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: width,
            kCVPixelBufferHeightKey as String: height,
        ])
        guard writer.canAdd(input) else { throw Failure("The H.264 encoder can't take \(width)×\(height).") }
        writer.add(input)
        guard writer.startWriting() else { throw Failure(writer.error?.localizedDescription ?? "Could not start the video file.") }
        writer.startSession(atSourceTime: .zero)
    }

    /// Appends one top-to-bottom RGB24 frame (width × height × 3 bytes). Blocks until the encoder takes it.
    func append(rgb: Data) throws {
        lock.lock(); defer { lock.unlock() }
        guard rgb.count == width * height * 3 else { throw Failure("A frame had \(rgb.count) bytes, expected \(width * height * 3).") }
        guard writer.status == .writing else { throw Failure(writer.error?.localizedDescription ?? "The video file is no longer open.") }
        while !input.isReadyForMoreMediaData {
            if writer.status != .writing { throw Failure(writer.error?.localizedDescription ?? "The encoder stopped.") }
            Thread.sleep(forTimeInterval: 0.002)
        }
        guard let pool = adaptor.pixelBufferPool else { throw Failure("No pixel buffers from the encoder.") }
        var pb: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &pb) == kCVReturnSuccess, let buffer = pb else {
            throw Failure("Could not get a pixel buffer.")
        }
        CVPixelBufferLockBaseAddress(buffer, [])
        let dst = CVPixelBufferGetBaseAddress(buffer)!.assumingMemoryBound(to: UInt8.self)
        let dstRow = CVPixelBufferGetBytesPerRow(buffer)
        let w = width, h = height
        rgb.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            let src = raw.bindMemory(to: UInt8.self).baseAddress!
            for y in 0..<h {
                var s = src + y * w * 3
                var d = dst + y * dstRow
                for _ in 0..<w {
                    d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = 255   // RGB -> BGRA
                    s += 3; d += 4
                }
            }
        }
        CVPixelBufferUnlockBaseAddress(buffer, [])
        let time = CMTime(value: frame, timescale: fps)
        guard adaptor.append(buffer, withPresentationTime: time) else {
            throw Failure(writer.error?.localizedDescription ?? "The encoder refused a frame.")
        }
        frame += 1
    }

    var frames: Int64 { lock.lock(); defer { lock.unlock() }; return frame }

    /// Finishes the file; calls back with nil on success or the reason it failed.
    func finish(_ done: @escaping (Error?) -> Void) {
        lock.lock()
        if frame == 0 { lock.unlock(); cancel(); done(Failure("No frames were rendered.")); return }
        input.markAsFinished()
        lock.unlock()
        writer.finishWriting { [writer] in
            done(writer.status == .completed ? nil : (writer.error ?? Failure("The video could not be finished.")))
        }
    }

    /// Stops and deletes the partial file.
    func cancel() {
        if writer.status == .writing { writer.cancelWriting() }
        try? FileManager.default.removeItem(at: url)
    }
}
