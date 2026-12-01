package main

import (
	"encoding/binary"
	"image"
)

// Whether a JPEG's EXIF orientation (5 to 8) swaps its width and height when drawn. Go's decoders read the stored size
// and ignore the orientation, while browsers and Messenger's clients apply it; a phone's camera stores a photo held
// upright this way. The first EXIF block with a readable TIFF header decides, as in Chromium's decoder (an empty
// "Exif" block before the real one is passed over); anything unreadable is taken as not turned.
func jpegTurnedSideways(data []byte) bool {
	if len(data) < 4 || data[0] != 0xFF || data[1] != 0xD8 {
		return false
	}
	for at := 2; at+2 <= len(data); {
		// Fill bytes, and stray bytes before a marker, are passed over as Go's decoder and libjpeg do.
		if data[at] != 0xFF || data[at+1] == 0xFF {
			at++
			continue
		}
		marker := data[at+1]
		switch {
		// Start of scan or end of image: the metadata segments are all before it.
		case marker == 0xDA || marker == 0xD9:
			return false
		// Restart markers and TEM stand alone, with no length after them.
		case marker >= 0xD0 && marker <= 0xD7 || marker == 0x01:
			at += 2
			continue
		}
		if at+4 > len(data) {
			return false
		}
		length := int(binary.BigEndian.Uint16(data[at+2:]))
		if length < 2 || at+2+length > len(data) {
			return false
		}
		body := data[at+4 : at+2+length]
		if marker == 0xE1 && len(body) >= 6 && string(body[:6]) == "Exif\x00\x00" {
			if orientation, readable := exifOrientation(body[6:]); readable {
				return orientation >= 5 && orientation <= 8
			}
		}
		at += 2 + length
	}
	return false
}

// The EXIF orientation of a PNG, 0 when it has none: its eXIf chunk, read only before the pixels (IDAT), where the PNG
// specification places it and libpng reads it.
func pngOrientation(data []byte) uint16 {
	if len(data) < 8 || string(data[:8]) != "\x89PNG\r\n\x1a\n" {
		return 0
	}
	for at := 8; at+8 <= len(data); {
		length := uint64(binary.BigEndian.Uint32(data[at:]))
		if uint64(at)+12+length > uint64(len(data)) {
			return 0
		}
		switch string(data[at+4 : at+8]) {
		case "IDAT", "IEND":
			return 0
		case "eXIf":
			orientation, _ := exifOrientation(data[at+8 : at+8+int(length)])
			return orientation
		}
		at += 12 + int(length)
	}
	return 0
}

// The picture as drawn: an EXIF orientation of 2 to 8 applied to its pixels. Any other is upright.
func applyOrientation(stored *image.NRGBA, orientation uint16) *image.NRGBA {
	if orientation < 2 || orientation > 8 {
		return stored
	}
	width, height := stored.Rect.Dx(), stored.Rect.Dy()
	drawn := image.NewNRGBA(image.Rect(0, 0, width, height))
	if orientation >= 5 {
		drawn = image.NewNRGBA(image.Rect(0, 0, height, width))
	}
	for y := 0; y < height; y++ {
		for x := 0; x < width; x++ {
			var to image.Point
			switch orientation {
			case 2: // mirrored
				to = image.Pt(width-1-x, y)
			case 3: // upside down
				to = image.Pt(width-1-x, height-1-y)
			case 4: // mirrored upside down
				to = image.Pt(x, height-1-y)
			case 5: // mirrored across the diagonal
				to = image.Pt(y, x)
			case 6: // turned a quarter clockwise
				to = image.Pt(height-1-y, x)
			case 7: // mirrored across the other diagonal
				to = image.Pt(height-1-y, width-1-x)
			case 8: // turned a quarter counter-clockwise
				to = image.Pt(y, width-1-x)
			}
			copy(drawn.Pix[drawn.PixOffset(to.X, to.Y):][:4], stored.Pix[stored.PixOffset(stored.Rect.Min.X+x, stored.Rect.Min.Y+y):][:4])
		}
	}
	return drawn
}

// The Orientation tag (0x0112) of IFD0 in a TIFF block, 0 when it has none or holds it in a shape no reader accepts
// (a single SHORT). readable is false when the block is not TIFF at all.
func exifOrientation(tiff []byte) (orientation uint16, readable bool) {
	if len(tiff) < 8 {
		return 0, false
	}
	var order binary.ByteOrder
	switch string(tiff[:2]) {
	case "II":
		order = binary.LittleEndian
	case "MM":
		order = binary.BigEndian
	default:
		return 0, false
	}
	if order.Uint16(tiff[2:]) != 42 {
		return 0, false
	}
	ifd := order.Uint32(tiff[4:])
	if ifd > uint32(len(tiff)-2) {
		return 0, false
	}
	count := int(order.Uint16(tiff[ifd:]))
	for i := 0; i < count; i++ {
		entry := int(ifd) + 2 + 12*i
		if entry+12 > len(tiff) {
			return 0, true
		}
		if order.Uint16(tiff[entry:]) != 0x0112 {
			continue
		}
		// One SHORT, held in the first two bytes of the value field.
		if order.Uint16(tiff[entry+2:]) != 3 || order.Uint32(tiff[entry+4:]) != 1 {
			return 0, true
		}
		return order.Uint16(tiff[entry+8:]), true
	}
	return 0, true
}
