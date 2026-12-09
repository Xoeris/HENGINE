# E5 F12 offline render (HOFFLINE) check, with Grease Pencil and VFX: drives ipc_render_image in native & hybrid modes.
# Usage: python3 Tests/e5_offline_render.py /abs/path/to/HENGINECore
import json, os, struct, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 640, 480
shm = f"/dev/shm/hzvp-e5f12-{os.getpid()}"
env = dict(os.environ, HENGINE_RENDERER=os.environ.get("HENGINE_RENDERER", "native"))
p = subprocess.Popen([core], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env,
                     cwd=os.path.dirname(core), text=True)
msgs, lock = [], threading.Lock()
def reader():
    for line in p.stdout:
        with lock: msgs.append(line.rstrip())
threading.Thread(target=reader, daemon=True).start()
def send(o): p.stdin.write(json.dumps(o) + "\n"); p.stdin.flush()
def wait_msg(pred, t=15.0):
    end = time.time() + t
    while time.time() < end:
        with lock:
            for i, m in enumerate(msgs):
                try: j = json.loads(m)
                except Exception: continue
                if pred(j): del msgs[:i + 1]; return j
        time.sleep(0.02)
    return None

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
time.sleep(0.8)

# 1. Trigger F12 offline render at 160x90, 8 samples, 3 bounces
send({"type": "ipc_render_image", "width": 160, "height": 90, "samples": 8, "bounces": 3})
j = wait_msg(lambda j: j.get("type") == "render_done", t=15.0)
check("F12 render_done succeeded", j and j.get("ok") is True and j.get("width") == 160 and j.get("height") == 90, j)

path = j.get("path", "") if j else ""
lin = j.get("linear_path", "") if j else ""
exists = bool(path) and os.path.exists(path) and os.path.getsize(path) == 8 + 160 * 90 * 4
check("F12 output .rgba written with exact size", exists, f"{path} ({os.path.getsize(path) if os.path.exists(path) else 0} bytes)")
lin_ok = bool(lin) and os.path.exists(lin) and os.path.getsize(lin) == 8 + 160 * 90 * 3 * 4
check("F12 output .rgbf linear written with exact size", lin_ok, f"{lin} ({os.path.getsize(lin) if os.path.exists(lin) else 0} bytes)")

if exists:
    raw = open(path, "rb").read()[8:]
    sums = [raw[i] + raw[i + 1] + raw[i + 2] for i in range(0, len(raw), 4)]
    mn, mx = min(sums), max(sums)
    check("F12 image has sky + lit cube contrast", (mx - mn) > 30, f"min_sum={mn} max_sum={mx}")

for f in (path, lin):
    if f and os.path.exists(f):
        try: os.unlink(f)
        except OSError: pass

size = [0, 0]
# 2. Grease Pencil and VFX are laid over the render; geometry hides strokes behind it, ghosts (id < 0) are not rendered
def render(region=None):
    data = {"width": 320, "height": 180, "samples": 8, "bounces": 3, **(dict(zip(("rx", "ry", "rw", "rh"), region)) if region else {})}
    send({"type": "ipc_render_image", "data": data})
    j = wait_msg(lambda j: j.get("type") == "render_done", t=60.0)
    if not j or not j.get("ok"): return None
    file = open(j["path"], "rb").read()
    size[:] = struct.unpack("<ii", file[:8])
    raw = file[8:]
    for f in (j["path"], j.get("linear_path", "")):
        if f and os.path.exists(f): os.unlink(f)
    return [tuple(raw[i:i + 3]) for i in range(0, len(raw), 4)]
count = lambda px, f: sum(1 for r, g, b in px if f(r, g, b))
red = lambda r, g, b: r > 200 and g < 70 and b < 70
green = lambda r, g, b: g > 180 and r < 90 and b < 90
blue = lambda r, g, b: b > 180 and r < 70 and g < 70
base = render()
send({"type": "ipc_gp_strokes", "data": {"data": [1, 1, 0.1, 0.1, 1, 8, 2, -1.5, 1.4, 0, 1.5, 1.6, 0,
                                                  2, 0.1, 1, 0.1, 1, 8, 2, -0.2, 0.4, 0, 0.2, 0.4, 0,
                                                  -3, 0.1, 0.1, 1, 1, 8, 2, -1.5, 1.2, 0, 1.5, 1.2, 0]}})
time.sleep(0.5)
gp = render()
check("F12 draws Grease Pencil strokes", base and gp and count(gp, red) > count(base, red) + 150, gp and count(gp, red))
check("F12 hides a stroke inside the cube and skips onion-skin ghosts", gp and count(gp, green) < 20 and count(gp, blue) < 20,
      gp and (count(gp, green), count(gp, blue)))
# render region: the cropped image has the region's size and shows the stroke where the full frame has it
part = render((0.25, 0.0, 0.5, 0.5))
check("render region returns the cropped image", part and size == [160, 90] and len(part) == 160 * 90, size)
if part and gp:
    expect = sum(1 for y in range(90) for x in range(80, 240) if red(*gp[y * 320 + x]))
    check("render region places the stroke as the full frame does", expect > 20 and 0.6 * expect < count(part, red) < 1.5 * expect,
          (count(part, red), expect))
send({"type": "ipc_gp_strokes", "data": {"data": []}})
send({"type": "ipc_set_vfx", "data": {"id": "VfxTest", "kind": 2, "mode": 1, "target": "CubeNode", "color": [1.0, 0.45, 0.1], "intensity": 1.5, "playing": True}})
time.sleep(1.2)
fire = render()
hot = lambda r, g, b: r > 220 and g > 90 and b < 120 and r - b > 120
check("F12 draws VFX fire", base and fire and count(fire, hot) > count(base, hot) + 100, fire and count(fire, hot))

# VFX lightning must light the render, not cover it
send({"type": "ipc_set_vfx", "data": {"id": "VfxTest", "kind": 1, "mode": 1, "target": "CubeNode", "color": [0.55, 0.75, 1.0], "intensity": 1.5, "playing": True}})
time.sleep(0.8)
bolt = render()
lum = lambda px: sum(map(sum, px)) / len(px)
check("F12 with VFX lightning keeps the scene visible", base and bolt and lum(bolt) > 0.9 * lum(base), bolt and (round(lum(bolt)), round(lum(base))))

p.stdin.close(); time.sleep(0.2); p.kill()
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)
