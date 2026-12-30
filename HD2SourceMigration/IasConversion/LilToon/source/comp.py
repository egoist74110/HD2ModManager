import sys
from pathlib import Path
R=Path(__file__).resolve().parent/'src/liltoon_hd2_next/native_backend'
sys.path[:0]=[str(R),str(R/'runtime')]; sys.dont_write_bytecode=True
if __name__=='__main__':
    import compiler
    compiler.compile_request(sys.argv[1],R.parent/'resources/reference_pack/reference_pack.json',sys.argv[2],4,None)
