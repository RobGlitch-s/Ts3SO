import json
import socket
def adm(port,line):
    s=socket.create_connection(("127.0.0.1",int(port)),10); s.settimeout(40); s.sendall((line+"\n").encode())
    r=b""
    while not r.endswith(b"\n"): r+=s.recv(1<<20)
    return json.loads(r)
def st(port,desc):
    r=adm(port,f"@20 MP_STATUS {desc}").get("report") or ""
    p=r.split(":")
    return p
