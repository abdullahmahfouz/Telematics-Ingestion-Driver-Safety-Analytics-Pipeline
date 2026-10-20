import { useEffect, useRef } from "react";
import mapboxgl from "mapbox-gl";
import "mapbox-gl/dist/mapbox-gl.css";
import type { Feature, LineString } from "geojson";
import type { TelematicsRecord } from "../types/telematics";
import { isHarshAcceleration, isHarshBraking, isHarshCornering } from "../safety/thresholds";

const MAPBOX_TOKEN = import.meta.env.VITE_MAPBOX_TOKEN as string | undefined;

interface TripMapProps {
  records: TelematicsRecord[];
}

/**
 * Reads a color straight from the CSS custom property defined in index.css, so the map's
 * JS-only paint/marker options (which can't reference var(...) directly) stay in sync with
 * the theme instead of carrying their own hardcoded copy that can silently drift from it.
 */
function themeColor(cssVariable: string): string {
  return getComputedStyle(document.documentElement).getPropertyValue(cssVariable).trim();
}

export function TripMap({ records }: TripMapProps) {
  const mapContainerRef = useRef<HTMLDivElement | null>(null);
  const mapRef = useRef<mapboxgl.Map | null>(null);
  const markersRef = useRef<mapboxgl.Marker[]>([]);

  useEffect(() => {
    if (!MAPBOX_TOKEN || !mapContainerRef.current || mapRef.current) return;

    mapboxgl.accessToken = MAPBOX_TOKEN;
    mapRef.current = new mapboxgl.Map({
      container: mapContainerRef.current,
      style: "mapbox://styles/mapbox/light-v11",
      center: [-79.3832, 43.6532],
      zoom: 12,
    });

    return () => {
      mapRef.current?.remove();
      mapRef.current = null;
    };
  }, []);

  useEffect(() => {
    const map = mapRef.current;
    if (!map || records.length === 0) return;

    markersRef.current.forEach((marker) => marker.remove());
    markersRef.current = [];

    const chronological = [...records].reverse();
    const coordinates = chronological.map((r): [number, number] => [r.longitude, r.latitude]);

    const drawTrail = () => {
      const trailGeoJson: Feature<LineString> = {
        type: "Feature",
        properties: {},
        geometry: { type: "LineString", coordinates },
      };

      if (map.getSource("trip-trail")) {
        (map.getSource("trip-trail") as mapboxgl.GeoJSONSource).setData(trailGeoJson);
      } else {
        map.addSource("trip-trail", { type: "geojson", data: trailGeoJson });
        map.addLayer({
          id: "trip-trail-line",
          type: "line",
          source: "trip-trail",
          paint: { "line-color": themeColor("--secondary"), "line-width": 3 },
        });
      }
    };

    if (map.isStyleLoaded()) {
      drawTrail();
    } else {
      map.once("load", drawTrail);
    }

    // A pin per reading would bury the trail (a 1 Hz trip is dozens of pins, and every idle
    // second stacks another on the same spot), so the line carries the route and pins mark
    // only what matters: where the trip started, where it is now, and each harsh event.
    const addMarker = (record: TelematicsRecord, color: string, label: string) => {
      const marker = new mapboxgl.Marker({ color })
        .setLngLat([record.longitude, record.latitude])
        .setPopup(
          new mapboxgl.Popup({ offset: 12 }).setText(
            `${label} — ${new Date(record.timestamp).toLocaleTimeString()}, ${record.speedKmh.toFixed(1)} km/h`,
          ),
        )
        .addTo(map);

      markersRef.current.push(marker);
    };

    addMarker(chronological[0], themeColor("--success-text"), "Start");

    chronological.forEach((record) => {
      const events = [
        isHarshBraking(record.accelerationXG) && "Harsh braking",
        isHarshCornering(record.accelerationYG) && "Harsh cornering",
        isHarshAcceleration(record.accelerationXG) && "Harsh acceleration",
      ].filter(Boolean);

      if (events.length > 0) {
        addMarker(record, themeColor("--danger-text"), events.join(" + "));
      }
    });

    if (chronological.length > 1) {
      addMarker(chronological[chronological.length - 1], themeColor("--secondary"), "Latest");
    }

    const bounds = coordinates.reduce(
      (b, coord) => b.extend(coord),
      new mapboxgl.LngLatBounds(coordinates[0], coordinates[0]),
    );

    // The container may not have had its final size yet when the map was constructed
    // (e.g. data arrives before layout settles on first load) — resize before fitting
    // so Mapbox recalculates against the real canvas dimensions.
    map.resize();
    map.fitBounds(bounds, { padding: 60, maxZoom: 16 });
  }, [records]);

  if (!MAPBOX_TOKEN) {
    return (
      <div className="map-placeholder">
        <p>Map requires a Mapbox access token.</p>
        <p>
          Add <code>VITE_MAPBOX_TOKEN=pk.your_token</code> to <code>client/.env.local</code> and restart the dev
          server.
        </p>
      </div>
    );
  }

  return <div ref={mapContainerRef} className="trip-map" />;
}
