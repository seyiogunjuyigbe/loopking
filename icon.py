import math
try: import cairo
except ImportError: import cairocffi as cairo
S=1024
s=cairo.ImageSurface(cairo.FORMAT_ARGB32,S,S); c=cairo.Context(s)
def rounded(x,y,w,h,r):
    c.new_sub_path()
    for cx,cy,a in ((x+w-r,y+r,-90),(x+w-r,y+h-r,0),(x+r,y+h-r,90),(x+r,y+r,180)):
        c.arc(cx,cy,r,math.radians(a),math.radians(a+90))
    c.close_path()
# macOS icon grid: 824px tile centred on 1024
g=cairo.LinearGradient(0,100,0,924); g.add_color_stop_rgb(0,.17,.17,.20); g.add_color_stop_rgb(1,.07,.07,.09)
rounded(100,100,824,824,186); c.set_source(g); c.fill()
orange=(1.0,.58,.12); c.set_source_rgb(*orange)
R=270; c.set_line_width(58); c.set_line_cap(cairo.LINE_CAP_ROUND)
start,end=math.radians(-35),math.radians(285)
c.arc(512,512,R,start,end); c.stroke()
# arrowhead at the end of the arc, pointing clockwise
px,py=512+R*math.cos(end),512+R*math.sin(end)
tx,ty=-math.sin(end),math.cos(end); nx,ny=math.cos(end),math.sin(end)
c.move_to(px+tx*105,py+ty*105); c.line_to(px+nx*78,py+ny*78); c.line_to(px-nx*78,py-ny*78); c.close_path(); c.fill()
c.set_source_rgb(.97,.97,.95); c.set_line_width(46)
for x,h in ((392,90),(452,200),(512,300),(572,170),(632,100)):
    c.move_to(x,512-h/2); c.line_to(x,512+h/2); c.stroke()
s.write_to_png('icon.png')
