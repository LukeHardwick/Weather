
CREATE TYPE precipitation_type AS ENUM (
    'no_precipitation',
    'rain',
    'freezing_rain',
    'snow',
    'hail'
);

CREATE TYPE cloud_type AS ENUM(
    'invalid_cloud_classification',
    'no_cloud',
    'cirrus',
    'cirrocumulus',
    'altocumulus',
    'altostratus',
    'nimbostratus',
    'stratocumulus',
    'stratus',
    'cumulus',
    'cumulonimbus',
    'unknown',
    'cumulus_congestus'
);

CREATE TABLE latitudes(
    centre real NOT NULL,
    lower_boundary real,
    upper_boundary real,
    CONSTRAINT latitudes_pkey PRIMARY KEY (centre),
    CONSTRAINT latitudes_centre_check ((centre >= -90) AND (centre <= 90)),
    CONSTRAINT latitudes_upper_boundary_check CHECK ((lower_boundary >= -90) AND (lower_boundary <= 90)),
    CONSTRAINT latitudes_upper_boundary_check CHECK ((upper_boundary >= -90) AND (upper_boundary <= 90)),
    CONSTRAINT latitudes_boundary_check CHECK ((lower_boudary < centre) AND (upper_boundary > centre)
);

COMMENT ON COLUMN latitudes.centre IS 'Latitude in degrees (-90 to 90).';
COMMENT ON COLUMN latitudes.lower_boudary IS 'Latitude in degrees (-90 to 90) and must be less than centre';
COMMENT ON COLUMN latitudes.upper_boundary IS 'Latitude in degrees (-90 to 90) and must be greater than centre';

CREATE TABLE longitudes(
    centre real NOT NULL,
    lower_boundary real,
    upper_boundary real,
    CONSTRAINT longitudes_pkey PRIMARY KEY (centre),
    CONSTRAINT longitudes_centre_check ((centre >= -180) AND (centre <= 180)),
    CONSTRAINT longitudes_upper_boundary_check CHECK ((lower_boundary >= -180) AND (lower_boundary <= 180)),
    CONSTRAINT longitudes_upper_boundary_check CHECK ((upper_boundary >= -180) AND (upper_boundary <= 180)),
    CONSTRAINT longitudes_boundary_check CHECK ((lower_boudary < centre) AND (upper_boundary > centre)
);

COMMENT ON COLUMN longitudes.centre IS 'Longitude in degrees (-180 to 180).';
COMMENT ON COLUMN longitudes.lower_boudary IS 'Longitude in degrees (-180 to 180) and must be less than centre';
COMMENT ON COLUMN longitudes.upper_boundary IS 'Longitude in degrees (-180 to 180) and must be greater than centre';

CREATE TABLE time_steps (
    "time" timestamptz NOT NULL,
    CONSTRAINT time_steps_pkey PRIMARY KEY ("time")
);

COMMENT ON COLUMN time_steps. "time" IS 'Observation time stored as PostgresSQL timestamp; represented as Unix time in the application';

CREATE TABLE cloud_types(
    type cloud_type NOT NULL,
    density real,
    CONSTRAINT cloud_types_pkey PRIMARY KEY (type)
);

COMMENT ON COLUMN cloud_types.type IS 'Enum value, cloud_types.';
COMMENT ON COLUMN cloud_types.density IS 'Cloud density in kg/m^3 (SI Unit)';

INSERT INTO cloud_types (type, density) VALUES
('altocumulus', 0.0004),
('altostratus', 0.0004),
('cirrocumulus', 3e-05),
('cirrostratus', 3e-05),
('cirrus', 3e-05),
('cumulonimbus', 0.002),
('cumulus', 0.000275),
('nimbostratus', 0.001),
('statocumulus', 0.00045),
('stratus', 0.000275),
('invalid_cloud_classification', NULL),
('no_cloud', NULL),
('unknown', NULL),
('cumulus_congestus', NULL);

CREATE TABLE pressure_levels(
    pressure_level integer NOT NULL,
    CONSTRAINT pressure_levels_pkey PRIMARY KEY (pressure_level)
);

COMMENT ON COLUMN pressure_levels.pressure_level IS 'Atmospheric pressure level in Pascals (PA, SI Unit). Stored as an integer because source datasets use discrete pressure levels.';

CREATE TABLE surface_conditions(
    "time" timestamptz NOT NULL,
    latitude real NOT NULL,
    longitude real NOT NUL,
    precipitation_rate real,
    precipitation_type precipitation_type,
    fog_fraction real,
    visibility real,
    CONSTRAINT surface_conditions_pkey PRIMARY KEY ("time", latitude, longitude),
    CONSTRAINT surface_conditions_time_fkey FOREIGN KEY ("time") REFERENCES time_steps("time"),
    CONSTRAINT surface_conditions_latitude_fkey FOREIGN KEY (latitude) REFERENCES latitudes(centre),
    CONSTRAINT surface_conditions_longitude_fkey FOREIGN KEY (longitude) REFERENCES longitudes(centre),
    CONSTRAINT surface_conditions_precipitation_rate_check CHECK (precipitation_rate >= 0),
    CONSTRAINT surface_conditions_fog_fraction_check CHECK (((fog_fraction >= (0)::double precision) AND (fog_fraction <= (1)::double precision))),
    CONSTRAINT surface_conditions_visiblity_check CHECK (visibility >= 0)
);

CREATE TABLE atmospheric_profiles(
    "time" timestamptz NOT NULL,
    latitude real NOT NULL,
    longitude real NOT NULL,
    pressure_level integer NOT NULL,
    air_temperature real,
    relative_humidity real,
    geopotential_height real,
    wind_direction real,
    wind_speed real,
    wind_vertical_speed real,
    CONSTRAINT atmospheric_profiles_pkey PRIMARY KEY ("time", latitude, longitude, pressure_level),
    CONSTRAINT atmospheric_profiles_time_fkey FOREIGN KEY ("time") REFERENCES time_steps("time"),
    CONSTRAINT atmospheric_profiles_latitude_fkey FOREIGN KEY (latitude) REFERENCES latitudes(centre),
    CONSTRAINT atmospheric_profiles_longitude_fkey FOREIGN KEY (longitude) REFERENCES longitudes(centre),
    CONSTRAINT atmospheric_profiles_pressure_level_fkey FOREIGN KEY (pressure_level) REFERENCES pressure_levels(pressure_level)
);

CREATE TABLE cloud_layers(
    "time" timestamptz NOT NULL,
    latitude real NOT NULL,
    longitude real NOT NULL,
    cloud_base real NOT NULL,
    cloud_top real NOT NULL,
    cloud_type cloud_type NOT NULL,
    coverage real NOT NULL,
    CONSTRAINT cloud_layers_pkey PRIMARY KEY ("time", latitude, longitude, cloud_base, cloud_top),
    CONSTRAINT cloud_layers_time_fkey FOREIGN KEY ("time") REFERENCES time_steps("time"),
    CONSTRAINT cloud_layers_latitude_fkey FOREIGN KEY (latitude) REFERENCES latitudes(centre),
    CONSTRAINT cloud_layers_longitude_fkey FOREIGN KEY (longitude) REFERENCES longitudes(centre),
    CONSTRAINT cloud_layers_check CHECK ((cloud_top > cloud_base)),
    CONSTRAINT cloud_layers_coverage_check CHECK (((coverage >= (0)::double precision) AND (coverage <= (1)::double precision))),
    CONSTRAINT cloud_layers_type_fkey FOREIGN KEY (cloud_type) REFERENCES cloud_types(type)
);

CREATE UNLOGGED TABLE staging_latitudes (
    centre real,
    lower_boundary real,
    upper_boundary real
);

CREATE UNLOGGED TABLE staging_longitudes(
    centre real,
    lower_boundary real,
    upper_boundary real
);

CREATE UNLOGGED TABLE staging_pressure_levels(
    pressure_level integer
);

CREATE UNLOGGED TABLE staging_fog_fractions(
    "time" timestamptz,
    latitude real,
    longitude real,
    fog_Fraction real
);

CREATE UNLOGGED TABLE staging_visibilities(
    "time" timestamptz,
    latitude real,
    longitude real,
    visibility real
);

CREATE UNLOGGED TABLE staging_air_temperatures (
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    relative_humidity real
);

CREATE UNLOGGED TABLE staging_relative_humidities(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    relative_humidity real
);

CREATE UNLOGGED TABLE staging_geopotential_heights(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    geopotential_height real
);

CREATE UNLOGGED TABLE staging_wind_direction(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    wind_direction real
);

CREATE UNLOGGED TABLE staging_wind_speeds(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    wind_speed real
);

CREATE UNLOGGED TABLE staging_wind_vertical_speeds(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    wind_vertical_speed real
);

CREATE UNLOGGED TABLE staging_cloud_coverages(
    "time" timestamptz,
    latitude real,
    longitude real,
    total_coverage real,
    high_coverage real,
    medium_coverage real,
    low_coverage real
);

CREATE UNLOGGED TABLE staging_surface_conditions(
    "time" timestamptz,
    latitude real,
    longitude real,
    precipitation_rate real,
    precipitation_type precipitation_type,
    fog_fraction real,
    visiblity real,
    CONSTRAINT uq_staging_surface_conditions UNIQUE ("time", latitude, longitude)
);

CREATE UNLOGGED TABLE staging_atmospheric_profiles(
    "time" timestamptz,
    latitude real,
    longitude real,
    pressure_level integer,
    air_temperature real,
    relative_humidity real,
    geopotential_height real,
    wind_direction real,
    wind_speed real,
    wind_vertical_speed real,
    CONSTRAINT uq_staging_atmosperic_profiles UNIQUE ("time", latitude, longitude, pressure_level)
);

CREATE UNLOGGED TABLE staging_cloud_layers(
    "time" timestamptz,
    latitude real,
    longitude real,
    cloud_base real,
    cloud_top real,
    cloud_type cloud_type,
    coverage real
);
