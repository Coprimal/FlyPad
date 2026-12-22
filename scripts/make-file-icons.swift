#!/usr/bin/env swift
// Renders the vendored file-type SVGs to PNGs for the apps that cannot load SVG (Linux, Windows fallback).
//
//   swift scripts/make-file-icons.swift
//
// Input:  assets/file-icons/svg/<name>.svg
// Outputs (committed):
//   assets/file-icons/png/<name>.png     16 px, transparent
//   assets/file-icons/png/<name>@2x.png  32 px, transparent

import AppKit
import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

// MARK: - Paths (relative to this script: <repo>/scripts/make-file-icons.swift)

let scriptURL = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
let repoURL = scriptURL.deletingLastPathComponent().deletingLastPathComponent()
let svgDirURL = repoURL.appendingPathComponent("assets/file-icons/svg")
let pngDirURL = repoURL.appendingPathComponent("assets/file-icons/png")

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data("make-file-icons: \(message)\n".utf8))
    exit(1)
}

// MARK: - Pixel buffers

let sRGB = CGColorSpace(name: CGColorSpace.sRGB)!

/// An 8-bit premultiplied RGBA bitmap context with an exact pixel size, cleared to transparent.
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

/// Draws `image` (vector, from the SVG) to fill a square `size` px canvas.
func render(_ image: NSImage, size: Int) -> CGImage {
    let ctx = makeContext(size, size)
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(cgContext: ctx, flipped: false)
    image.draw(in: NSRect(x: 0, y: 0, width: size, height: size), from: .zero, operation: .sourceOver, fraction: 1)
    NSGraphicsContext.restoreGraphicsState()
    guard let out = ctx.makeImage() else { fail("cannot render \(size) px image") }
    return out
}

/// True when at least one pixel is not fully transparent (catches SVGs NSImage drew as nothing).
func hasInk(_ image: CGImage) -> Bool {
    let ctx = makeContext(image.width, image.height)
    ctx.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
    guard let data = ctx.data else { return false }
    let px = data.bindMemory(to: UInt8.self, capacity: image.width * image.height * 4)
    for i in 0..<(image.width * image.height) where px[i * 4 + 3] > 0 { return true }
    return false
}

// MARK: - Render every SVG

let svgURLs: [URL]
do {
    svgURLs = try FileManager.default.contentsOfDirectory(at: svgDirURL, includingPropertiesForKeys: nil)
        .filter { $0.pathExtension == "svg" }
        .sorted { $0.lastPathComponent < $1.lastPathComponent }
} catch { fail("cannot list \(svgDirURL.path): \(error)") }
if svgURLs.isEmpty { fail("no SVGs in assets/file-icons/svg") }

do {
    try FileManager.default.createDirectory(at: pngDirURL, withIntermediateDirectories: true)
} catch { fail("cannot create \(pngDirURL.path): \(error)") }

for url in svgURLs {
    let name = url.deletingPathExtension().lastPathComponent
    guard let image = NSImage(contentsOf: url) else { fail("cannot load \(url.lastPathComponent)") }
    for (size, file) in [(16, "\(name).png"), (32, "\(name)@2x.png")] {
        let png = render(image, size: size)
        if !hasInk(png) { fail("\(url.lastPathComponent) rendered blank at \(size) px") }
        writePNG(png, to: pngDirURL.appendingPathComponent(file))
    }
}
print("wrote \(svgURLs.count * 2) PNGs to assets/file-icons/png")
