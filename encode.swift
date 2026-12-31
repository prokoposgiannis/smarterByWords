import AVFoundation
import Foundation

func fail(_ message: String) -> Never {
    FileHandle.standardError.write((message + "\n").data(using: .utf8)!)
    exit(1)
}

let a = CommandLine.arguments
guard a.count == 6, let w = Int(a[2]), let h = Int(a[3]), let fps = Int32(a[4]) else { fail("usage: encode out w h fps sound") }
let url = URL(fileURLWithPath: a[1])
try? FileManager.default.removeItem(at: url)

guard let writer = try? AVAssetWriter(outputURL: url, fileType: .mp4) else { fail("cannot create \(a[1])") }
let input = AVAssetWriterInput(mediaType: .video, outputSettings: [
    AVVideoCodecKey: AVVideoCodecType.h264,
    AVVideoWidthKey: w,
    AVVideoHeightKey: h,
    AVVideoColorPropertiesKey: [
        AVVideoColorPrimariesKey: AVVideoColorPrimaries_ITU_R_709_2,
        AVVideoTransferFunctionKey: AVVideoTransferFunction_ITU_R_709_2,
        AVVideoYCbCrMatrixKey: AVVideoYCbCrMatrix_ITU_R_709_2,
    ],
    AVVideoCompressionPropertiesKey: [
        AVVideoAverageBitRateKey: 5_000_000,
        AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel,
    ],
])
input.expectsMediaDataInRealTime = false
let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: [
    kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
    kCVPixelBufferWidthKey as String: w,
    kCVPixelBufferHeightKey as String: h,
])
writer.add(input)

let asset = AVURLAsset(url: URL(fileURLWithPath: a[5]))
guard let track = asset.tracks(withMediaType: .audio).first, let reader = try? AVAssetReader(asset: asset) else { fail("cannot read \(a[5])") }
let samples = AVAssetReaderTrackOutput(track: track, outputSettings: [AVFormatIDKey: kAudioFormatLinearPCM])
reader.add(samples)
let audio = AVAssetWriterInput(mediaType: .audio, outputSettings: [
    AVFormatIDKey: kAudioFormatMPEG4AAC,
    AVSampleRateKey: 44100,
    AVNumberOfChannelsKey: 2,
    AVEncoderBitRateKey: 192_000,
])
audio.expectsMediaDataInRealTime = false
writer.add(audio)
guard writer.startWriting() else { fail("\(String(describing: writer.error))") }
writer.startSession(atSourceTime: .zero)

guard reader.startReading() else { fail("\(String(describing: reader.error))") }
let audioDone = DispatchSemaphore(value: 0)
audio.requestMediaDataWhenReady(on: DispatchQueue(label: "audio")) {
    while audio.isReadyForMoreMediaData {
        guard let next = samples.copyNextSampleBuffer(), audio.append(next) else {
            audio.markAsFinished()
            audioDone.signal()
            return
        }
    }
}

let row = w * 4
var frame = [UInt8](repeating: 0, count: row * h)
var index: Int64 = 0
while fread(&frame, 1, frame.count, stdin) == frame.count {
    while !input.isReadyForMoreMediaData {
        if writer.status == .failed { fail("\(String(describing: writer.error))") }
        usleep(2000)
    }
    var pixels: CVPixelBuffer?
    guard let pool = adaptor.pixelBufferPool,
          CVPixelBufferPoolCreatePixelBuffer(nil, pool, &pixels) == kCVReturnSuccess, let buffer = pixels
    else { fail("no pixel buffer") }
    CVPixelBufferLockBaseAddress(buffer, [])
    let base = CVPixelBufferGetBaseAddress(buffer)!
    let stride = CVPixelBufferGetBytesPerRow(buffer)
    frame.withUnsafeBytes { src in
        for y in 0..<h { memcpy(base + y * stride, src.baseAddress! + y * row, row) }
    }
    CVPixelBufferUnlockBaseAddress(buffer, [])
    if !adaptor.append(buffer, withPresentationTime: CMTime(value: index, timescale: fps)) {
        fail("\(String(describing: writer.error))")
    }
    index += 1
}

input.markAsFinished()
audioDone.wait()
let done = DispatchSemaphore(value: 0)
writer.finishWriting { done.signal() }
done.wait()
if writer.status != .completed || index == 0 { fail("encoding failed: \(String(describing: writer.error))") }
