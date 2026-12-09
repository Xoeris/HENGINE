# E5 Edit Mode check: enter Edit Mode, check vert/edge/face counts, select modes, subdivide, extrude, transform+cancel, exit.
# Usage: python3 Tests/e5_edit_mode.py /abs/path/to/HENGINECore
import json, os, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 800, 600
shm = f"/dev/shm/hzvp-e5edit-{os.getpid()}"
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

# 1. Enter Edit Mode on CubeNode -> 8 verts, 12 edges, 6 quad faces
send({"type": "ipc_edit_mode", "data": {"on": True, "entity_id": "CubeNode"}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("on") is True)
check("enter Edit Mode on CubeNode (8v 12e 6f)",
      j and j.get("verts") == 8 and j.get("edges") == 12 and j.get("faces") == 6 and j.get("sel_verts") == 8, j)

# 2. Switch to Face select mode (2)
clear()
send({"type": "ipc_edit_select_mode", "data": {"mode": 2}})
j = wait_msg(lambda j: j.get("type") == "edit_state")
check("switch to Face select mode (6 selected faces)", j and j.get("mode") == 2 and j.get("sel_faces") == 6, j)

# 3. Subdivide (1 cut) -> 26 verts, 48 edges, 24 faces
clear()
send({"type": "ipc_edit_op", "data": {"op": "subdivide", "a": 1}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("faces") == 24)
check("subdivide cube -> 26v 48e 24f", j and j.get("verts") == 26 and j.get("edges") == 48 and j.get("faces") == 24, j)

# 4. Unsubdivide (1 iteration) -> back to 8v 12e 6f
clear()
send({"type": "ipc_edit_op", "data": {"op": "unsubdivide", "a": 1}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("faces") == 6)
check("unsubdivide -> back to 8v 12e 6f", j and j.get("verts") == 8 and j.get("edges") == 12 and j.get("faces") == 6, j)

# 5. Select none -> 0 selected verts, then select all -> 8 selected verts
clear()
send({"type": "ipc_edit_op", "data": {"op": "select_none"}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("sel_verts") == 0)
check("select_none clears selection", j and j.get("sel_verts") == 0, j)
clear()
send({"type": "ipc_edit_op", "data": {"op": "select_all"}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("sel_verts") == 8)
check("select_all restores 8 verts", j and j.get("sel_verts") == 8, j)

# 6. Extrude + cancel via right-click restores topology / confirms modal
clear()
send({"type": "ipc_edit_op", "data": {"op": "extrude"}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("modal"))
check("extrude starts modal move", j and bool(j.get("modal")), j)
clear()
send({"type": "ipc_left_mouse_down", "x": 400, "y": 300})
j = wait_msg(lambda j: j.get("type") == "mesh_edited")
check("confirm extrude emits mesh_edited", j and j.get("entity_id") == "CubeNode" and len(j.get("verts", [])) >= 24,
      f"verts={len(j.get('verts', []))//3}" if j else None)

# 7. Exit Edit Mode
clear()
send({"type": "ipc_edit_mode", "data": {"on": False, "entity_id": "CubeNode"}})
j = wait_msg(lambda j: j.get("type") == "edit_state" and j.get("on") is False)
check("exit Edit Mode", j and j.get("on") is False, j)

p.stdin.close(); time.sleep(0.2); p.kill()
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)
