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

// The logo is a blue wing on a transparent background. The silhouette alone is a blob at 18 pt, so the
// darker grooves between the feathers are cut out (widened to about 1.25 px at 36 px) to keep them readable.
func ramp(_ v: Double, _ lo: Double, _ hi: Double) -> Double { min(max((v - lo) / (hi - lo), 0), 1) }

var mask = [UInt8](repeating: 0, count: width * height)
var opaque = [Bool](repeating: false, count: width * height)
var green = [Double](repeating: 0, count: width * height)
for y in 0..<height {
    for x in 0..<width {
        let c = rgba(x, y)
        let i = y * width + x
        // Faint specks around the art (alpha below 0.5) are dropped.
        mask[i] = UInt8((ramp(c.a, 0.5, 0.9) * 255).rounded())
        opaque[i] = c.a > 0.9
        // Un-premultiplied green channel: high on the lit feathers, low in the shaded grooves.
        green[i] = c.a > 0 ? c.g / c.a : 0
    }
}

guard let glyphBox = boundingBox(width: width, height: height, { x, y in mask[y * width + x] > 127 })
else { fail("no wing pixels found in the logo") }
print("status glyph box \(glyphBox)")

let gap = max(1, Int((max(glyphBox.width, glyphBox.height) / 36 * 1.25).rounded()))

/// Box filter along one axis (radius `gap`): `any` dilates, otherwise erodes.
func boxFilter(_ src: [Bool], any: Bool, step: Int, count: Int, lines: Int, lineStep: Int) -> [Bool] {
    var out = [Bool](repeating: false, count: src.count)
    for line in 0..<lines {
        let start = line * lineStep
        var run = 0  // pixels in the window that are true (dilate) or false (erode)
        func hit(_ k: Int) -> Bool { any ? src[start + k * step] : !src[start + k * step] }
        for k in 0..<min(gap, count) where hit(k) { run += 1 }
        for k in 0..<count {
            if k + gap < count, hit(k + gap) { run += 1 }
            if k - gap - 1 >= 0, hit(k - gap - 1) { run -= 1 }
            // Pixels outside the image count as transparent when eroding.
            let clipped = !any && (k - gap < 0 || k + gap >= count)
            out[start + k * step] = any ? run > 0 : (run == 0 && !clipped)
        }
    }
    return out
}
func filter2D(_ src: [Bool], any: Bool) -> [Bool] {
    let rows = boxFilter(src, any: any, step: 1, count: width, lines: height, lineStep: width)
    return boxFilter(rows, any: any, step: width, count: height, lines: width, lineStep: 1)
}
/// Mean of `src` over a (2r+1) px square, by two running-sum passes.
func boxBlur(_ src: [Double], radius r: Int) -> [Double] {
    func pass(_ a: [Double], step: Int, count: Int, lines: Int, lineStep: Int) -> [Double] {
        var out = [Double](repeating: 0, count: a.count)
        for line in 0..<lines {
            let start = line * lineStep
            var sum = 0.0, n = 0
            for k in 0..<min(r, count) { sum += a[start + k * step]; n += 1 }
            for k in 0..<count {
                if k + r < count { sum += a[start + (k + r) * step]; n += 1 }
                if k - r - 1 >= 0 { sum -= a[start + (k - r - 1) * step]; n -= 1 }
                out[start + k * step] = sum / Double(n)
            }
        }
        return out
    }
    let rows = pass(src, step: 1, count: width, lines: height, lineStep: width)
    return pass(rows, step: width, count: height, lines: width, lineStep: 1)
}
// A groove is a thin line clearly darker than the wing around it, well inside the wing (the shaded
// outer edge is dark too, but stays).
let interior = filter2D(filter2D(opaque, any: false), any: false)
let localGreen = boxBlur(green, radius: gap)
var groove = [Bool](repeating: false, count: width * height)
for i in 0..<(width * height) { groove[i] = interior[i] && green[i] < localGreen[i] - 0.12 }
let grooveZone = filter2D(groove, any: true)
for i in 0..<(width * height) where grooveZone[i] { mask[i] = 0 }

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
