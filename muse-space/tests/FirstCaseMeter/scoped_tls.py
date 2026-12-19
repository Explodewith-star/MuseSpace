"""Test-only untouched TCP forwarding; route by connection ordinal, never read credentials or change DNS globally."""
import contextlib
import select
import shutil
import socket
import socketserver
import threading

ALIAS='muse-firstcase-pg-tls'

def certificate(run, d, prefix, root, alias=ALIAS, create_ca=False):
    ca=d/(root+'.pem'); ckey=d/(root+'.key')
    if create_ca:
        run(['openssl','req','-new','-newkey','rsa:2048','-nodes','-x509','-days','1',
             '-subj','/CN=Disposable scope '+root,'-addext','basicConstraints=critical,CA:TRUE,pathlen:0',
             '-addext','keyUsage=critical,keyCertSign,cRLSign','-keyout',str(ckey),'-out',str(ca)])
    key=d/(prefix+'.key'); csr=d/(prefix+'.csr'); leaf=d/(prefix+'.crt')
    run(['openssl','req','-new','-newkey','rsa:2048','-nodes','-subj','/CN=Disposable loopback leaf',
         '-keyout',str(key),'-out',str(csr)])
    extension=d/(prefix+'.ext')
    # Alias mismatch test keeps ordinary IP verification healthy; only the protected DNS name differs.
    extension.write_text('basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\n'
                         f'extendedKeyUsage=serverAuth\nsubjectAltName=DNS:{alias},IP:127.0.0.1\n')
    run(['openssl','x509','-req','-in',str(csr),'-CA',str(ca),'-CAkey',str(ckey),'-CAcreateserial',
         '-days','1','-extfile',str(extension),'-out',str(leaf)])
    return ca,leaf,key

def clone_server(run,d,alt_port,start):
    # Caller has made the fixture grant but not provisioned any task. Both filesets are entirely synthetic.
    run(['pg_ctl','-D',str(d/'data'),'-m','fast','-w','stop'])
    try:
        shutil.copytree(d/'data',d/'alt-data')
    finally:
        start()
    return AltServer(run,d,alt_port)

class AltServer:
    def __init__(self,run,d,port):
        self.run,self.d,self.port=run,d,port
    def stop(self):
        if (self.d/'alt-data/postmaster.pid').exists():
            self.run(['pg_ctl','-D',str(self.d/'alt-data'),'-m','fast','-w','stop'])
    def use(self,leaf,key):
        self.stop()
        self.run(['pg_ctl','-D',str(self.d/'alt-data'),'-l',str(self.d/'alt.log'),'-w','-o',
                  f"-p {self.port} -c ssl_cert_file='{leaf}' -c ssl_key_file='{key}'",'start'])

class Forward(socketserver.BaseRequestHandler):
    def handle(self):
        with self.server.lock:
            self.server.seen+=1
            if self.server.seen>len(self.server.routes):
                return
            port=self.server.routes[self.server.seen-1]
        try:
            with socket.create_connection(('127.0.0.1',port),4) as dest:
                peers={self.request:dest,dest:self.request}
                while (ready:=select.select(list(peers),[],[],5)[0]):
                    for side in ready:
                        data=side.recv(16384)
                        if not data: return
                        peers[side].sendall(data)
        except OSError:
            pass

@contextlib.contextmanager
def forward(*ports):
    class Server(socketserver.ThreadingTCPServer):
        daemon_threads=True
        def handle_error(self,*_):
            pass
    with Server(('127.0.0.1',0),Forward) as listener:
        listener.routes=ports; listener.seen=0; listener.lock=threading.Lock()
        worker=threading.Thread(target=listener.serve_forever,daemon=True); worker.start()
        try:
            yield listener.server_address[1]
        finally:
            listener.shutdown(); worker.join(3)
        assert listener.seen==len(ports), f'fixture transport count {listener.seen}/{len(ports)}'
