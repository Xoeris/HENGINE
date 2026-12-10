# E5 visuals check: Edit Mode overlay, sculpt brush ring, weight heatmap, snow, rain, particles, fog, lightning, Grease Pencil and VFX are visible in the frame.
# The other e5 tests read data only. Usage: python3 tests/e5_mode_visuals.py /abs/path/to/HENGINECore
import json, math, mmap, os, struct, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 800, 600
shm = f"/dev/shm/hzvp-e5scu-{os.getpid()}"
env = dict(os.environ, HENGINE_RENDERER=os.environ.get("HENGINE_RENDERER", "native"))
p = subprocess.Popen([core], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env,
                     cwd=os.path.dirname(core), text=True)
msgs, lock = [], threading.Lock()
def reader():
    for line in p.stdout:
        with lock: msgs.append(line.rstrip())
threading.Thread(target=reader, daemon=True).start()
def send(o): p.stdin.write(json.dumps(o) + "\n"); p.stdin.flush()
def wait_msg(pred, t=3.0):
    end = time.time() + t
    while time.time() < end:
        with lock:
            for i, m in enumerate(msgs):
                try: j = json.loads(m)
                except Exception: continue
                if pred(j): del msgs[:i + 1]; return j
        time.sleep(0.02)
    return None
def clear():
    time.sleep(0.15)
    with lock: msgs.clear()

def sub(a, b): return [a[i] - b[i] for i in range(3)]
def cross(a, b): return [a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]]
def dot(a, b): return sum(a[i]*b[i] for i in range(3))
def norm(a): l = math.sqrt(dot(a, a)); return [x / l for x in a]
yaw, pitch, dist, fov, tgt = 35.0, 22.0, 6.5, 45.0, [0, 0.4, 0]
d2r = math.pi / 180
eye = [tgt[0] + dist*math.cos(pitch*d2r)*math.sin(yaw*d2r), tgt[1] + dist*math.sin(pitch*d2r), tgt[2] + dist*math.cos(pitch*d2r)*math.cos(yaw*d2r)]
f = norm(sub(tgt, eye)); r = [math.cos(yaw*d2r), 0, -math.sin(yaw*d2r)]; u = cross(r, f)
def project(pnt):
    v = sub(pnt, eye); z = dot(v, f); t = math.tan(fov*d2r/2); a = W / H
    return ((dot(v, r)/z/(t*a)) * 0.5 + 0.5) * W, (1 - ((dot(v, u)/z/t) * 0.5 + 0.5)) * H

ok = True
def check(name, cond, extra=""):
    global ok
    ok &= bool(cond)
    print(("PASS " if cond else "FAIL ") + name + (f"  ({extra})" if extra else ""))

send({"type": "ipc_hello", "protocol": 1})
send({"type": "ipc_attach_viewport", "offscreen": True, "shm": shm, "width": W, "height": H})
t0 = time.time()
while not os.path.exists(shm) or os.path.getsize(shm) < 32:
    if time.time() - t0 > 15: print("no shm"); p.kill(); sys.exit(1)
    time.sleep(0.05)
time.sleep(1.0)
clear()

def frame():
    fd = open(shm, "rb"); m = mmap.mmap(fd.fileno(), 0, access=mmap.ACCESS_READ)
    fw, fh, slot = struct.unpack_from("<III", m, 8); off = 32 + slot*fw*fh*4
    px = bytes(m[off:off + fw*fh*4]); m.close(); fd.close(); return fw, fh, px

def frame_pixels():
    px = frame()[2]
    return [tuple(px[i:i+3]) for i in range(0, len(px), 4)]
def pixels():
    time.sleep(0.6)
    return frame_pixels()
def count(px, f): return sum(1 for p in px if f(*p))
orange = lambda r, g, b: r > 230 and 120 < g < 190 and b < 80          # selected edges / dots
blue = lambda r, g, b: b > 150 and r < 80 and g < 90                   # weight 0

send({"type": "ipc_select_entity", "entity_id": "CubeNode"}); base = pixels()
send({"type": "ipc_edit_mode", "data": {"on": True, "entity_id": "CubeNode"}}); ed = pixels()
check("Edit Mode draws selected edges", count(ed, orange) > count(base, orange) + 200, f"{count(base, orange)} -> {count(ed, orange)}")
send({"type": "ipc_edit_mode", "data": {"on": False, "entity_id": "CubeNode"}}); obj = pixels()
check("leaving Edit Mode removes them", count(obj, orange) < count(base, orange) + 100, count(obj, orange))
send({"type": "ipc_set_sculpt", "enabled": True, "brush": "draw", "radius": 0.5, "strength": 0.0})
time.sleep(0.3)
# the IPC input path places the brush cursor during a stroke (strength 0 leaves the mesh as it is)
for kind, x in (("down", 400), ("move", 406), ("up", 406)):
    send({"type": f"ipc_left_mouse_{kind}", "x": x, "y": 300})
sc = pixels()
# ring: neutral pixels that got much brighter than the same pixel without it
ring = sum(1 for a, c in zip(obj, sc) if min(c) > 150 and max(c) - min(c) < 30 and sum(c) - sum(a) > 180)
check("sculpt mode draws the brush ring", ring > 150, ring)
send({"type": "ipc_weight_mode", "on": True}); wt = pixels()
check("weight paint draws the heatmap", count(wt, blue) > count(sc, blue) + 1000, f"{count(sc, blue)} -> {count(wt, blue)}")

send({"type": "ipc_weight_mode", "on": False}); send({"type": "ipc_set_sculpt", "enabled": False})

# weather and particles (changed pixels against a still frame)
changed = lambda a, c: sum(1 for x, y in zip(a, c) if sum(abs(i - j) for i, j in zip(x, y)) > 24)
still = pixels()
send({"type": "ipc_set_weather", "snow": True, "snow_intensity": 1.0}); sn = pixels()
flakes = sum(1 for x, y in zip(still, sn) if min(y) > 200 and sum(y) - sum(x) > 150)
check("snow draws flakes", flakes > 100, flakes)
send({"type": "ipc_set_weather", "rain": True, "rain_intensity": 1.0, "rain_opacity": 0.9}); rn = pixels()
check("rain changes the frame", changed(still, rn) > 3000, changed(still, rn))
send({"type": "ipc_set_weather"}); dry = pixels()
check("weather off restores the frame", changed(still, dry) < 500, changed(still, dry))
send({"type": "ipc_set_emitter", "enabled": True, "playing": True, "position": [-1.5, 0.3, 0], "size": 0.08, "rate": 200})
time.sleep(1.0); em = pixels()
check("particle emitter draws", changed(dry, em) > 800, changed(dry, em))
send({"type": "ipc_set_emitter", "enabled": False})
path = f"/dev/shm/hzvp-e5vis-cloud-{os.getpid()}"
data = [v for i in range(40) for v in (1.2 + 0.04 * i, 0.3 + 0.03 * i, 0.0, 0.12, 0.2, 0.9, 1.0, 0.8)]
open(path, "wb").write(struct.pack(f"{len(data)}f", *data))
bright = []
for additive in (False, True):
    send({"type": "ipc_set_particles", "slot": 0, "path": path, "count": 40, "additive": additive})
    bright.append(sum(sum(p) for p in pixels()))
check("particle cloud draws, additive is brighter", changed(dry, pixels()) > 1000 and bright[1] > bright[0], bright[1] - bright[0])
os.unlink(path)

send({"type": "ipc_set_particles", "slot": 0, "count": 0}); clear_sky = pixels()
send({"type": "ipc_set_weather", "fog": True, "fog_density": 0.5}); fg = pixels()
mean = lambda px: sum(map(sum, px)) / len(px)
check("weather fog veils the scene", changed(clear_sky, fg) > len(fg) // 3 and mean(fg) > mean(clear_sky) + 30, f"{mean(clear_sky):.0f} -> {mean(fg):.0f}")
send({"type": "ipc_set_weather", "lightning": True, "lightning_rate": 60, "lightning_radius": 8})
best, end = 0, time.time() + 5
while time.time() < end and best < 3000:  # a strike lasts well under a second, once per second at this rate
    best = max(best, sum(1 for a, c in zip(clear_sky[::4], frame_pixels()[::4]) if sum(c) - sum(a) > 120))
check("lightning strikes light the frame", best >= 3000, best)
send({"type": "ipc_set_weather"}); over = pixels()
check("fog and lightning off restore the frame", changed(clear_sky, over) < 500, changed(clear_sky, over))

# Grease Pencil: strokes show, the eraser hit test and the floor drawing plane answer, an over-long count is harmless
def mouse(msg, x, y, held):
    send({"type": "ipc_vp_input", "data": {"msg": msg, "wparam": 1 if held else 0, "lparam": x | (y << 16), "x": x, "y": y, "inside": True}})
send({"type": "ipc_gp_strokes", "data": {"data": [7, 1, 0.2, 0.2, 1, 8, 2, -2.2, 0.2, 0.8, -1.0, 1.5, 0.8]}}); gp = pixels()
red = lambda px: count(px, lambda r, g, b: r > 220 and g < 90 and b < 90)
check("Grease Pencil strokes are drawn", red(gp) > red(over) + 200, f"{red(over)} -> {red(gp)}")
at = [(x, y) for y in range(60, 540, 2) for x in range(0, W, 2)
      if gp[y * W + x][0] > 220 and gp[y * W + x][1] < 90 and over[y * W + x][0] < 200]
if at:
    x, y = at[len(at) // 2]
    clear()
    send({"type": "ipc_gp_mode", "data": {"tool": "erase", "radius": 10}}); mouse(0x201, x, y, True); mouse(0x202, x, y, False)
    j = wait_msg(lambda j: j.get("type") == "gp_erase")
    check("eraser hits the stroke under the mouse", j and j.get("id") == 7, j)
clear()
send({"type": "ipc_gp_mode", "data": {"tool": "draw", "plane": 1}})
mouse(0x201, 300, 450, True); mouse(0x200, 360, 470, True); mouse(0x202, 360, 470, False)
j = wait_msg(lambda j: j.get("type") == "gp_stroke")
pts = j.get("points", []) if j else []
check("drawing on the floor plane gives points with y = 0", len(pts) >= 6 and all(abs(v) < 1e-3 for v in pts[1::3]), pts)
send({"type": "ipc_gp_mode", "data": {"tool": "none"}})
send({"type": "ipc_gp_strokes", "data": {"data": [1, 1, 1, 1, 1, 2, 1000000, 0, 0, 0]}}); trunc = pixels()
check("a truncated stroke list draws nothing", p.poll() is None and changed(over, trunc) < 500, changed(over, trunc))
send({"type": "ipc_gp_strokes", "data": {"data": []}})

# VFX objects on the cube
clean = pixels()
for kind, name in ((2, "fire"), (3, "water"), (4, "wind"), (1, "lightning")):
    d = {"id": "VfxTest", "kind": kind, "mode": 1, "target": "CubeNode", "color": [0.6, 0.75, 1.0], "intensity": 1.5, "playing": True}
    send({"type": "ipc_set_vfx", "data": d}); time.sleep(0.8); fx = pixels()
    # the VFX object adds its own icon / marker: compare with it present but not playing
    send({"type": "ipc_set_vfx", "data": dict(d, playing=False)}); idle = pixels()
    check(f"VFX {name} is drawn", changed(idle, fx) > 300, changed(idle, fx))

p.stdin.close(); time.sleep(0.2); p.kill()
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)
