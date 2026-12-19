import getpass,json,os,pathlib,re,sys,tempfile,urllib.request,urllib.error
os.umask(0o077)
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,*a): return None
def normalize(raw):
    value=raw.replace('\x1b[200~','').replace('\x1b[201~','').strip().strip('"').strip("'")
    value=re.sub(r'^Bearer\s+','',value,flags=re.I)
    return value if re.fullmatch(r'[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+',value) else None
def main():
    if not sys.stdin.isatty():sys.exit('Interactive SSH required')
    print('Copy the long-lived access token, not its name. Right-click to paste. Input is invisible.')
    for _ in range(3):
        token=normalize(getpass.getpass('Home Assistant token: '))
        if token:break
        print('Paste failed or wrong format. Use right-click or Ctrl+Shift+V, then Enter.')
    else:sys.exit('No valid token format. Nothing sent.')
    try:
        req=urllib.request.Request('http://127.0.0.1:8123/api/states',headers={'Authorization':'Bearer '+token})
        with urllib.request.build_opener(urllib.request.ProxyHandler({}),NoRedirect()).open(req,timeout=12) as response:
            lights=[s for s in json.load(response) if re.fullmatch('light[.][a-z0-9_]+',s['entity_id'])]
    except urllib.error.HTTPError as e:
        sys.exit({401:'HTTP 401: token rejected. Create a new long-lived token on this Home Assistant.',403:'HTTP 403: access denied. Check account permissions and IP restrictions.'}.get(e.code,'HTTP error '+str(e.code)))
    except (TimeoutError,urllib.error.URLError):sys.exit('Home Assistant unavailable at 127.0.0.1:8123')
    except (ValueError,TypeError,KeyError):sys.exit('Unexpected response from Home Assistant')
    if not lights:sys.exit('Login OK, but no visible light entities')
    for i,l in enumerate(lights,1):print(i,l['entity_id'],l['attributes'].get('friendly_name',''),l['state'])
    n=input('Printer lamp number: ').strip()
    if not n.isdecimal() or not 1<=int(n)<=len(lights):sys.exit('No selection')
    l=lights[int(n)-1]
    if l['state'] not in ('on','off'):sys.exit('Lamp unavailable')
    folder=pathlib.Path.home()/'.config'/'sven-light'
    folder.mkdir(mode=0o700,exist_ok=True)
    with tempfile.NamedTemporaryFile('w',dir=folder,delete=False) as f:
        json.dump(dict(entity=l['entity_id'],token=token),f)
    os.replace(f.name,folder/'light.json')
    print('Linked:',l['entity_id'])
if __name__=='__main__':main()
