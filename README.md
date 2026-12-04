Send telemetry data - altitude, heading, throttle, thrust, engines, propellants - 
via http to a backend service. Tries to minimize the blocking time in the main
game thread by passing data via shared memory to a separate thread.

Big caveat: requires JRBudda's Kerbal Engineer Redux. That's what does the 
heavy lifting in terms of calculating stats. This code just passes data out of
KSP for the backend to use. See https://github.com/jrbudda/KerbalEngineer


# test plan

1. on launchpad
1. launch: observe propellants, engines, thrust, attitude, etc.
1. in orbit with a maneuver node ahead - observe maneuver node data
1. single-stage craft in orbit
1. multiple stage craft launch from pad
1. freighter-style craft with engines and propellant as payload
1. unladen freighter-style craft with too many engines, some of them turned off

