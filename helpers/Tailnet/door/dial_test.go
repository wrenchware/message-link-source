package main

import (
	"bytes"
	"context"
	"io"
	"net"
	"net/netip"
	"strconv"
	"strings"
	"testing"
	"time"

	"tailscale.com/ipn/ipnstate"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
	"tailscale.com/types/views"
)

func TestDialSecret(t *testing.T) {
	good := strings.Repeat("ab", dialSecretLength)
	if secret, ok := dialSecret("dial " + good); !ok || len(secret) != dialSecretLength || secret[0] != 0xab {
		t.Fatalf("dialSecret(good) = %x, %v", secret, ok)
	}
	for _, line := range []string{"dial", "dial ", "dial " + good[2:], "dial " + good + "00", "dial " + strings.Repeat("zz", dialSecretLength), "DIAL " + good, " dial " + good} {
		if _, ok := dialSecret(line); ok {
			t.Errorf("dialSecret(%.12q) was taken", line)
		}
	}
}

// ask opens a connection to the door, sends secret and target, and returns the answer byte (-1 when the door closed without one) and the connection.
func ask(t *testing.T, d *dialDoor, secret []byte, target string) (int, net.Conn) {
	t.Helper()
	c, err := net.Dial("tcp", net.JoinHostPort("127.0.0.1", strconv.Itoa(d.port())))
	if err != nil {
		t.Fatal(err)
	}
	c.Write(append(append(append([]byte(nil), secret...), byte(len(target))), target...))
	c.SetReadDeadline(time.Now().Add(3 * time.Second))
	answer := make([]byte, 1)
	if _, err := io.ReadFull(c, answer); err != nil {
		c.Close()
		return -1, nil
	}
	return int(answer[0]), c
}

func TestDialDoor(t *testing.T) {
	secret := bytes.Repeat([]byte{7}, dialSecretLength)
	type asked struct {
		host string
		port uint16
	}
	seen := make(chan asked, 8)
	d, err := openDialDoor(secret, func(ctx context.Context, host string, port uint16) (net.Conn, byte) {
		seen <- asked{host, port}
		if host == "far" {
			near, far := net.Pipe()
			go func() {
				// The far end echoes one line back.
				buf := make([]byte, 5)
				io.ReadFull(far, buf)
				far.Write(buf)
				far.Close()
			}()
			return near, answerOpen
		}
		if host == "silent" {
			return nil, answerOpen
		}
		return nil, answerNoDevice
	})
	if err != nil {
		t.Fatal(err)
	}
	defer d.close()

	answer, c := ask(t, d, secret, "far:8642")
	if answer != answerOpen {
		t.Fatalf("far: answer %d", answer)
	}
	c.Write([]byte("hello"))
	echo := make([]byte, 5)
	if _, err := io.ReadFull(c, echo); err != nil || string(echo) != "hello" {
		t.Fatalf("far: echo %q, %v", echo, err)
	}
	c.Close()
	if got := <-seen; got != (asked{"far", 8642}) {
		t.Errorf("far: asked %+v", got)
	}

	if answer, _ := ask(t, d, secret, "100.101.102.103:80"); answer != answerNoDevice {
		t.Errorf("unknown device: answer %d", answer)
	}
	if got := <-seen; got != (asked{"100.101.102.103", 80}) {
		t.Errorf("address: asked %+v", got)
	}
	if answer, _ := ask(t, d, secret, "[fd7a:115c:a1e0::1]:443"); answer != answerNoDevice {
		t.Errorf("IPv6: answer %d", answer)
	}
	if got := <-seen; got != (asked{"fd7a:115c:a1e0::1", 443}) {
		t.Errorf("IPv6: asked %+v", got)
	}
	// Nothing opened, though the connect said open: said as no connection.
	if answer, _ := ask(t, d, secret, "silent:1"); answer != answerNoConnection {
		t.Errorf("silent: answer %d", answer)
	}
	<-seen

	// A wrong secret, or a target that isn't host:port, ends with nothing said and nothing asked.
	wrong := bytes.Repeat([]byte{8}, dialSecretLength)
	for _, c := range []struct {
		secret []byte
		target string
	}{{wrong, "far:8642"}, {secret, "far"}, {secret, "far:0"}, {secret, "far:70000"}, {secret, "a/b:80"}, {secret, ":80"}} {
		if answer, _ := ask(t, d, c.secret, c.target); answer != -1 {
			t.Errorf("%q: answer %d, want silence", c.target, answer)
		}
	}
	select {
	case got := <-seen:
		t.Errorf("a refused connection reached connect: %+v", got)
	default:
	}
}

func TestDialDoorWantsSecret(t *testing.T) {
	if _, err := openDialDoor([]byte("short"), nil); err == nil {
		t.Fatal("a short secret was taken")
	}
}

func peer(name, dns string, user tailcfg.UserID, tags []string, ips ...string) *ipnstate.PeerStatus {
	p := &ipnstate.PeerStatus{HostName: name, DNSName: dns, UserID: user}
	for _, ip := range ips {
		p.TailscaleIPs = append(p.TailscaleIPs, netip.MustParseAddr(ip))
	}
	if tags != nil {
		v := views.SliceOf(tags)
		p.Tags = &v
	}
	return p
}

func TestDialTarget(t *testing.T) {
	var k1, k2, k3, k4 key.NodePublic
	k1 = key.NewNode().Public()
	k2 = key.NewNode().Public()
	k3 = key.NewNode().Public()
	k4 = key.NewNode().Public()
	status := &ipnstate.Status{BackendState: "Running", Peer: map[key.NodePublic]*ipnstate.PeerStatus{
		k1: peer("Hermes-VM", "hermes-vm.tail1234.ts.net.", 1, nil, "100.64.0.5", "fd7a:115c:a1e0::5"),
		k2: peer("laptop", "laptop.tail1234.ts.net.", 2, nil, "100.64.0.6"),
		k3: peer("svc", "svc.tail1234.ts.net.", 0, []string{"tag:server"}, "100.64.0.7"),
		k4: peer("v6only", "v6only.tail1234.ts.net.", 1, nil, "fd7a:115c:a1e0::8"),
	}}
	owner := &identity{user: 1}
	cases := []struct {
		host   string
		self   *identity
		addr   string
		answer byte
		why    string
	}{
		{"100.64.0.5", owner, "100.64.0.5", answerOpen, ""},
		{"fd7a:115c:a1e0::5", owner, "fd7a:115c:a1e0::5", answerOpen, ""},
		{"::ffff:100.64.0.5", owner, "100.64.0.5", answerOpen, ""},
		{"hermes-vm", owner, "100.64.0.5", answerOpen, ""},
		{"hermes-vm.tail1234.ts.net", owner, "100.64.0.5", answerOpen, ""},
		{"HERMES-VM.tail1234.ts.net.", owner, "100.64.0.5", answerOpen, ""},
		{"v6only", owner, "fd7a:115c:a1e0::8", answerOpen, ""},
		// Another person's device, and a tagged one: never reached, and said as no device.
		{"100.64.0.6", owner, "", answerNoDevice, "other_user"},
		{"laptop", owner, "", answerNoDevice, "other_user"},
		{"svc", owner, "", answerNoDevice, "tagged"},
		{"100.64.0.99", owner, "", answerNoDevice, "no_device"},
		{"elsewhere.example.com", owner, "", answerNoDevice, "no_device"},
		// A tagged door can tell nobody apart, so it reaches nobody, the owner's own devices included.
		{"laptop", &identity{tagged: true}, "", answerNoDevice, "tagged_self"},
		{"hermes-vm", &identity{tagged: true}, "", answerNoDevice, "tagged_self"},
		{"hermes-vm", nil, "", answerOff, ""},
	}
	for _, c := range cases {
		addr, answer, why := dialTarget(c.self, status, c.host)
		if answer != c.answer || why != c.why || (c.addr != "" && addr != netip.MustParseAddr(c.addr)) {
			t.Errorf("dialTarget(%q) = %v, %d, %q; want %s, %d, %q", c.host, addr, answer, why, c.addr, c.answer, c.why)
		}
	}
	signedOut := &ipnstate.Status{BackendState: "NeedsLogin"}
	if _, answer, _ := dialTarget(owner, signedOut, "hermes-vm"); answer != answerSignedOut {
		t.Errorf("signed out: answer %d", answer)
	}
	starting := &ipnstate.Status{BackendState: "Starting", Peer: status.Peer}
	if _, answer, _ := dialTarget(owner, starting, "hermes-vm"); answer != answerOff {
		t.Errorf("starting: answer %d", answer)
	}
}
