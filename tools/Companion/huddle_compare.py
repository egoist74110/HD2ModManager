"""Run the independent HUDdle audit harness alongside the packaged local scanner."""
from contextlib import redirect_stdout
from io import StringIO
from huddle_test import instance,unit
with redirect_stdout(StringIO()):
    import cluster2 as ref

def compare(script=None):
    def normalized(points):
        return sorted((v.t,round(v.x,2),round(v.y,2),bool(v.locked)) for v in points.values() if v.cat=="ob")
    def check(items):
        vm,addon=instance(script)
        hud=ref.make()
        batch=[]
        for i,(rid,x,y,bits) in enumerate(items,1):
            unit(vm,addon,i,rid,x,bits,y,1)
            batch.append(dict(unit=i,kind=rid,x=x,y=y,z=1))
            hud.bits[i]=bits
        for tick in range(33):
            hud.tick(tick*.5,ref.table(batch) if tick%4==0 else None)
        s=addon.step(16)
        for attr in ("UO","CM"):
            expected=normalized(hud.x[attr].pois)
            actual=normalized(s.hud[attr].pois)
            if actual!=expected and len(items)==2 and items[0][0]==items[1][0] and abs(items[0][1]-items[1][1])<4:
                # Lua pairs() on userdata need not match integer order. Check
                # against the other original enumeration, never an epsilon.
                reverse=ref.make()
                for p in batch:
                    p["unit"]=3-p["unit"]
                    reverse.bits[p["unit"]]=items[0][3]
                for tick in range(33):
                    reverse.tick(tick*.5,ref.table(batch) if tick%4==0 else None)
                expected=normalized(reverse.x[attr].pois)
                for p in batch:p["unit"]=3-p["unit"]
            assert actual==expected,(items,actual,expected)
    n=0
    for rid,bits in [('d6a27adb179ad4ff','0001110000000011111'),('a57ae2a703c02899','111100000000000011111'),('f5f3207ca1b3a5d6','0001110000011111')]:
        for gap in (3,4,29,30,49,50,89,90):
            check([(rid,20,30,bits),(rid,20+gap,30,bits)])
            n+=1
    for gap in (29,30,35,36):
        check([('a1bdb3a13e3633dd',40,20,'00000001111111111'),('e3e46678b5b441fa',40+gap,20,'00')])
        n+=1
    check([('60302481eef86dd1',3.6,-53.2,'1111110000011111'),('60302481eef86dd1',-261.6,140.1,'1111110000011111'),
           ('f41432892465c5fd',6.8,-50.1,'11111111'),('e6d3a961347be4e3',6.6,-50.3,'11111111')])
    check([("a21f08920052c27e",180.1,-212.2,"111111111"),("d0444f56a7d86e2b",189.8,-176.3,"111111111")])
    check([("a21f08920052c27e",-155,5.6,"111111111"),("d0444f56a7d86e2b",-163.8,42,"111111111")])
    print("PASS upstream vs port UO and CM",n+3,"paired scenes")
if __name__=="__main__":compare()
