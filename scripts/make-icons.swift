#!/usr/bin/env swift
// Generates FlyPad's app icon and menu bar icon from assets/logo.png.
//
//   swift scripts/make-icons.swift
//
// Outputs (committed):
//   App/AppIcon.icns       app icon, art fitted to the macOS icon grid (824/1024)
//   App/StatusIcon.png     18 px template status icon (black + alpha)
//   App/StatusIcon@2x.png  36 px template status icon

import AppKit
import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

// MARK: - Paths (relative to this script: <repo>/scripts/make-icons.swift)

let scriptURL = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
let repoURL = scriptURL.deletingLastPathComponent().deletingLastPathComponent()
let logoURL = repoURL.appendingPathComponent("assets/logo.png")
let appDirURL = repoURL.appendingPathComponent("App")

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data("make-icons: \(message)\n".utf8))
    exit(1)
}

// MARK: - Pixel buffers

let sRGB = CGColorSpace(name: CGColorSpace.sRGB)!

/// An 8-bit premultiplied RGBA bitmap context with an exact pixel size.
func makeContext(_ width: Int, _ height: Int) -> CGContext {
    guard let ctx = CGContext(
        data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4,
        space: sRGB, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
    ) else { fail("cannot create a \(width)x\(height) bitmap") }
    ctx.clear(CGRect(x: 0, y: 0, width: width, height: height))
    ctx.interpolationQuality = .high
    return ctx
}

func writePNG(_ image: CGImage, to url: URL) {
    guard let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil)
    else { fail("cannot write \(url.lastPathComponent)") }
    CGImageDestinationAddImage(dest, image, nil)
    if !CGImageDestinationFinalize(dest) { fail("cannot write \(url.lastPathComponent)") }
}

/// Bounding box (in top-left pixel coordinates) of the pixels whose value passes `test`.
func boundingBox(width: Int, height: Int, _ test: (Int, Int) -> Bool) -> CGRect? {
    var minX = width, minY = height, maxX = -1, maxY = -1
    for y in 0..<height {
        for x in 0..<width where test(x, y) {
            minX = min(minX, x); maxX = max(maxX, x)
            minY = min(minY, y); maxY = max(maxY, y)
        }
    }
    guard maxX >= 0 else { return nil }
    return CGRect(x: minX, y: minY, width: maxX - minX + 1, height: maxY - minY + 1)
}

/// Draws `rect` (top-left pixel coordinates) of `image` into a square `size` px canvas,
/// scaled uniformly so its longer side is `fit` px, and centred.
func render(_ image: CGImage, crop rect: CGRect, size: Int, fit: CGFloat) -> CGImage {
    guard let cropped = image.cropping(to: rect) else { fail("cannot crop the logo") }
    let scale = fit / max(rect.width, rect.height)
    let w = rect.width * scale, h = rect.height * scale
    let ctx = makeContext(size, size)
    let s = CGFloat(size)
    ctx.draw(cropped, in: CGRect(x: (s - w) / 2, y: (s - h) / 2, width: w, height: h))
    guard let out = ctx.makeImage() else { fail("cannot render \(size) px image") }
    return out
}

// MARK: - Load the logo

guard let source = CGImageSourceCreateWithURL(logoURL as CFURL, nil),
      let logo = CGImageSourceCreateImageAtIndex(source, 0, nil)
else { fail("cannot read assets/logo.png") }

let width = logo.width, height = logo.height
let logoCtx = makeContext(width, height)
logoCtx.draw(logo, in: CGRect(x: 0, y: 0, width: width, height: height))
guard let logoData = logoCtx.data else { fail("cannot read logo pixels") }
let px = logoData.bindMemory(to: UInt8.self, capacity: width * height * 4)
// CGContext memory starts at the top row, so (x, y) here is top-left based, like CGImage.cropping.
func rgba(_ x: Int, _ y: Int) -> (r: Double, g: Double, b: Double, a: Double) {
    let i = (y * width + x) * 4
    return (Double(px[i]) / 255, Double(px[i + 1]) / 255, Double(px[i + 2]) / 255, Double(px[i + 3]) / 255)
}

try? FileManager.default.createDirectory(at: appDirURL, withIntermediateDirectories: true)

// MARK: - App icon

// macOS icons keep the art inside an 824 px square of the 1024 px canvas, with transparent margins.
let gridRatio: CGFloat = 824.0 / 1024.0
guard let artBox = boundingBox(width: width, height: height, { x, y in px[(y * width + x) * 4 + 3] > 127 })
else { fail("assets/logo.png is fully transparent") }
let artRatio = max(artBox.width, artBox.height) / CGFloat(max(width, height))
// Logo without a macOS-style margin: fit its art to the grid. Otherwise use the canvas as is.
let needsInset = artRatio > gridRatio + 0.02
let iconCrop = needsInset ? artBox : CGRect(x: 0, y: 0, width: width, height: height)
let iconFit = needsInset ? gridRatio : 1.0
print("logo \(width)x\(height), art box \(artBox), art ratio \(String(format: "%.3f", artRatio))"
    + (needsInset ? ", scaled to the 824/1024 grid" : ", already has a macOS margin"))

let tempURL = FileManager.default.temporaryDirectory
    .appendingPathComponent("flypad-icons-\(ProcessInfo.processInfo.processIdentifier)")
let iconsetURL = tempURL.appendingPathComponent("AppIcon.iconset")
do {
    try FileManager.default.createDirectory(at: iconsetURL, withIntermediateDirectories: true)
} catch { fail("cannot create \(iconsetURL.path): \(error)") }

for base in [16, 32, 128, 256, 512] {
    for scale in [1, 2] {
        let size = base * scale
        let name = scale == 1 ? "icon_\(base)x\(base).png" : "icon_\(base)x\(base)@2x.png"
        let image = render(logo, crop: iconCrop, size: size, fit: CGFloat(size) * iconFit)
        writePNG(image, to: iconsetURL.appendingPathComponent(name))
    }
}

let icnsURL = appDirURL.appendingPathComponent("AppIcon.icns")
let iconutil = Process()
iconutil.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
iconutil.arguments = ["-c", "icns", iconsetURL.path, "-o", icnsURL.path]
do { try iconutil.run() } catch { try? FileManager.default.removeItem(at: tempURL); fail("cannot run iconutil: \(error)") }
iconutil.waitUntilExit()
try? FileManager.default.removeItem(at: tempURL)
if iconutil.terminationStatus != 0 { fail("iconutil failed with status \(iconutil.terminationStatus)") }
print("wrote App/AppIcon.icns")

// MARK: - Template status icon

// Keep the note and the wings: pixels clearly brighter than the dark background AND coloured.
// The colour test drops the squircle's grey rim highlight, which is bright but neutral.
func ramp(_ v: Double, _ lo: Double, _ hi: Double) -> Double { min(max((v - lo) / (hi - lo), 0), 1) }

var mask = [UInt8](repeating: 0, count: width * height)
var isNote = [Bool](repeating: false, count: width * height)  // the orange note, vs the green/blue wings
for y in 0..<height {
    for x in 0..<width {
        let c = rgba(x, y)
        guard c.a > 0 else { continue }
        // Un-premultiply to judge the colour itself.
        let r = c.r / c.a, g = c.g / c.a, b = c.b / c.a
        let hi = max(r, g, b), lo = min(r, g, b)
        let brightness = ramp(hi, 0.28, 0.40)
        let chroma = ramp(hi - lo, 0.10, 0.22)
        let i = y * width + x
        mask[i] = UInt8((brightness * chroma * c.a * 255).rounded())
        isNote[i] = mask[i] > 127 && r > g && r > b
    }
}

guard let glyphBox = boundingBox(width: width, height: height, { x, y in mask[y * width + x] > 127 })
else { fail("no note/wings pixels found in the logo") }
print("status glyph box \(glyphBox)")

// The note and the wings touch, so at 18 pt they merge into one blob. Cut a gap of about
// 1.25 px (at 36 px) out of the wings around the note so the note stays readable.
let gap = Int((glyphBox.width / 36 * 1.25).rounded())
func nearNote(_ src: [Bool], step: Int, count: Int, lines: Int, lineStep: Int) -> [Bool] {
    // Box dilation along one axis with a running count (radius `gap`).
    var out = [Bool](repeating: false, count: src.count)
    for line in 0..<lines {
        let start = line * lineStep
        var run = 0
        for k in 0..<min(gap, count) where src[start + k * step] { run += 1 }
        for k in 0..<count {
            if k + gap < count, src[start + (k + gap) * step] { run += 1 }
            if k - gap - 1 >= 0, src[start + (k - gap - 1) * step] { run -= 1 }
            out[start + k * step] = run > 0
        }
    }
    return out
}
let rowsDilated = nearNote(isNote, step: 1, count: width, lines: height, lineStep: width)
let noteZone = nearNote(rowsDilated, step: width, count: height, lines: width, lineStep: 1)
for i in 0..<(width * height) where noteZone[i] && !isNote[i] { mask[i] = 0 }

// Black with the mask as alpha (premultiplied: RGB stays 0).
let maskCtx = makeContext(width, height)
guard let maskData = maskCtx.data else { fail("cannot build the status mask") }
let mp = maskData.bindMemory(to: UInt8.self, capacity: width * height * 4)
for i in 0..<(width * height) { mp[i * 4 + 3] = mask[i] }
guard let glyph = maskCtx.makeImage() else { fail("cannot build the status mask") }

for (size, name) in [(18, "StatusIcon.png"), (36, "StatusIcon@2x.png")] {
    writePNG(render(glyph, crop: glyphBox, size: size, fit: CGFloat(size)), to: appDirURL.appendingPathComponent(name))
    print("wrote App/\(name)")
}
