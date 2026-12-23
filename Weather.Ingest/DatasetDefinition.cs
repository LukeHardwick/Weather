using System.Collections.Frozen;
using System.Collections.Immutable;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

internal sealed class DatasetDefinition
{
    private static readonly FieldDefinition Terrain = new([0], null);
    private static readonly FieldDefinition Hourly = new([1, 2, 3, 4, 5, 6], null);
    private static readonly FieldDefinition HourlyInterval = new(Hourly.LeadHours, 3600);
    private static readonly FieldDefinition ThreeHourly = new([3, 6], null);
    private static readonly FieldDefinition ThreeHourlyMaximum = new(ThreeHourly.LeadHours, 10800);

    public static readonly DatasetDefinition Current = new();
    public int Version { get; } = 1;
    public string Dataset { get; } = CoverageLayout.DefaultDatasetCode;
    public ImmutableArray<int> ReferenceHoursUtc { get; } = [0, 6, 12, 18];
    public FrozenDictionary<string, FieldDefinition> Parameters { get; } =
        new Dictionary<string, FieldDefinition>(StringComparer.Ordinal)
        {
            ["CAPE_mixed_layer_lowest_500m"] = Hourly,
            ["CAPE_most_unstable_below_500hPa"] = Hourly,
            ["CAPE_surface"] = Hourly,
            ["CIN_mixed_layer_lowest_500m"] = Hourly,
            ["CIN_most_unstable_below_500hPa"] = Hourly,
            ["CIN_surface"] = Hourly,
            ["cloud_amount_below_1000ft_ASL"] = Hourly,
            ["cloud_amount_of_high_cloud"] = Hourly,
            ["cloud_amount_of_low_cloud"] = Hourly,
            ["cloud_amount_of_medium_cloud"] = Hourly,
            ["cloud_amount_of_total_cloud"] = Hourly,
            ["cloud_amount_of_total_convective_cloud"] = Hourly,
            ["cloud_amount_on_height_levels"] = Hourly,
            ["fog_fraction_at_screen_level"] = Hourly,
            ["geopotential_height_on_pressure_levels"] = Hourly,
            ["height_of_orography"] = Terrain,
            ["latent_heat_flux_at_surface_mean-PT01H"] = HourlyInterval,
            ["precipitation_accumulation-PT01H"] = HourlyInterval,
            ["precipitation_rate"] = Hourly,
            ["pressure_at_mean_sea_level"] = Hourly,
            ["pressure_at_tropopause"] = Hourly,
            ["radiation_flux_in_longwave_downward_at_surface"] = Hourly,
            ["radiation_flux_in_shortwave_direct_downward_at_surface"] = Hourly,
            ["radiation_flux_in_shortwave_total_downward_at_surface"] = Hourly,
            ["radiation_flux_in_uv_downward_at_surface"] = ThreeHourly,
            ["rainfall_accumulation-PT01H"] = HourlyInterval,
            ["rainfall_rate"] = Hourly,
            ["rainfall_rate_from_convection"] = Hourly,
            ["rainfall_rate_from_convection_max-PT01H"] = HourlyInterval,
            ["relative_humidity_at_screen_level"] = Hourly,
            ["relative_humidity_on_pressure_levels"] = Hourly,
            ["snow_depth_water_equivalent"] = Hourly,
            ["snowfall_rate"] = Hourly,
            ["snowfall_rate_from_convection"] = Hourly,
            ["snowfall_rate_from_convection_max-PT01H"] = HourlyInterval,
            ["snowfall_rate_from_convection_mean-PT01H"] = HourlyInterval,
            ["temperature_at_screen_level"] = Hourly,
            ["temperature_at_screen_level_max-PT01H"] = HourlyInterval,
            ["temperature_at_screen_level_min-PT01H"] = HourlyInterval,
            ["temperature_at_surface"] = Hourly,
            ["temperature_at_tropopause"] = Hourly,
            ["temperature_of_dew_point_at_screen_level"] = Hourly,
            ["temperature_on_pressure_levels"] = Hourly,
            ["visibility_at_screen_level"] = Hourly,
            ["wet_bulb_potential_temperature_on_pressure_levels"] = Hourly,
            ["wind_direction_at_10m"] = Hourly,
            ["wind_direction_on_pressure_levels"] = Hourly,
            ["wind_gust_at_10m"] = Hourly,
            ["wind_gust_at_10m_max-PT01H"] = HourlyInterval,
            ["wind_gust_at_10m_max-PT03H"] = ThreeHourlyMaximum,
            ["wind_speed_at_10m"] = Hourly,
            ["wind_speed_on_pressure_levels"] = Hourly,
            ["wind_vertical_velocity_on_pressure_levels"] = Hourly,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public FrozenSet<string> Expected(DateTime reference) =>
        Parameters.SelectMany(p => p.Value.LeadHours.Select(h => FileName(reference, h, p.Key)))
            .ToFrozenSet(StringComparer.Ordinal);

    // Canonical one-to-one encoding of parameter and lead within a dataset/coverage/reference run.
    public static string FileName(DateTime reference, int lead, string code) =>
        $"{MetOfficeFileName.FormatTime(reference.AddHours(lead))}-PT{lead:0000}H00M-{code}.nc";
}
