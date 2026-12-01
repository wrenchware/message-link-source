package main

import "encoding/binary"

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
