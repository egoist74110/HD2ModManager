"""Build a data-only bank from reviewed clips with the MDL3 SDK's offline encoder."""
import base64
import json
from pathlib import Path
import subprocess
import sys
import wave
import numpy as np

folder, sdk = (Path(arg).resolve() for arg in sys.argv[1:])
sys.path.insert(0,str(sdk))
import audio_adpcm

# Explicit list: do not pick up Chinese or experimental takes from a directory scan.
inputs = {f'v{i:02}': folder/'clips'/f'Eous_{i:02}.wav'
          for i in (1,2,3,26,18,10,12,13,14,17,20,7,23,16,25,24,5,11,4,9)}
inputs.update(q=folder/'Ming-preview'/'02-疑问.wav', giggle=folder/'Ming-preview'/'03-偷笑.wav')
fmt, align = audio_adpcm.fmt_chunk(1,48000)
def b64(data):
    return base64.b64encode(data).decode('ascii')

def convert(data, *args):
    return subprocess.check_output(['ffmpeg','-v','error','-i','pipe:0',*args,
                                    '-f','s16le','pipe:1'],input=data)

bank={'format':b64(fmt),'sounds':{}}
preview=[]
for key, path in inputs.items():
    pcm=convert(path.read_bytes(),'-ar','48000','-ac','1')
    samples=np.frombuffer(pcm,dtype='<i2').astype(float)
    if not 0.25 <= len(samples)/48000 <= 2.5 or np.max(abs(samples))<1000:
        raise ValueError(path)
    samples*=min(20000/np.max(abs(samples)),3800/np.sqrt(np.mean(samples**2)))
    encoded=audio_adpcm.encode(samples.astype('<i2').tolist(),1)
    decoded=convert(audio_adpcm.wav(fmt,encoded))
    result=np.frombuffer(decoded,dtype='<i2')
    if len(encoded)%align or not 0<=len(result)-len(samples)<512:
        raise ValueError(key)
    corr=np.corrcoef(samples,result[:len(samples)])[0,1]
    if not corr>.95 or np.max(abs(result.astype(float)))>=32767:
        raise ValueError((key,corr))
    print(key,len(encoded),round(corr,4))
    preview.extend([decoded,bytes(24000)])
    bank['sounds'][key]=b64(encoded)
out=folder/'v06'
out.mkdir(exist_ok=True)
(out/'bank.json').write_text(json.dumps(bank,separators=(',',':')),'ascii')
with wave.open(str(out/'bank-preview.wav'),'wb') as f:
    f.setparams((1,2,48000,0,'NONE','NONE'))
    f.writeframes(b''.join(preview))

