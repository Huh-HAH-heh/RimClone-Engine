# Planet surface and region coordinates

The current 4.608 km terrain is one local region on a spherical planet, not a separate flat world.

## Coordinate contract

Within each region, source and simulation coordinates stay metric and unchanged:

- +X: east
- +Y: height above the local spherical reference surface
- +Z: north

A region stores its centre latitude/longitude and the planet radius. Its local horizontal coordinates are geodesic distances from that centre. They are not multiplied by a latitude-dependent scale and are not stored in an equirectangular projection.

## Sphere mapping

PlanetRegionFrame uses the spherical exponential map:

P = (R + h)(U cos(d/R) + T sin(d/R))

where R is the planet radius, h is local height, d = sqrt(x² + z²), U is the region-centre radial direction and T is the normalized east/north tangent direction.

Global planet positions use double-precision ECEF coordinates. Rendering converts the local metre coordinates to the curved region patch; the terrain SDF, editing samples and region-local lengths remain in metres.

The renderer parallel-transports surface normals and directional light from the region-centre tangent frame to each point on the curved patch. Camera target and wireframe projection use the same curvature transform.

## Solar and compass

Solar ephemeris uses UTC date/time and the region latitude/longitude. Its direction is expressed in the same local ENU frame as the terrain. Compass bearings are clockwise from north; the camera's orbit yaw is converted to its actual viewing heading.

When multiple regions are introduced, each gets its own PlanetRegionFrame. Shared borders must be generated from the same global ECEF positions, not by stretching one flat global map. Region terrain remains an independent local density field; the planet frame only places it on the globe.
