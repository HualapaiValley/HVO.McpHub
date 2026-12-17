namespace HVO.McpHub.Provider.Weather;

public sealed record CurrentWeatherResponse(
    DateTimeOffset Timestamp, CurrentWeatherData Current, TodaysExtremesData? TodaysExtremes = null);

public sealed record WeatherHighsLowsResponse(
    DateTimeOffset Timestamp, WeatherDateRange DateRange, WeatherHighsLowsData Data);

public sealed record WeatherDateRange(DateTimeOffset Start, DateTimeOffset End);

public sealed class CurrentWeatherData
{
    public DateTimeOffset? RecordDateTime { get; init; }
    public decimal? OutsideTemperature { get; init; }
    public decimal? OutsideHumidity { get; init; }
    public decimal? InsideTemperature { get; init; }
    public decimal? InsideHumidity { get; init; }
    public decimal? WindSpeed { get; init; }
    public decimal? WindDirection { get; init; }
    public decimal? Barometer { get; init; }
    public short? BarometerTrend { get; init; }
    public decimal? RainRate { get; init; }
    public decimal? DailyRainAmount { get; init; }
    public decimal? MonthlyRainAmount { get; init; }
    public decimal? YearlyRainAmount { get; init; }
    public decimal? UvIndex { get; init; }
    public decimal? SolarRadiation { get; init; }
    public decimal? OutsideHeatIndex { get; init; }
    public decimal? OutsideWindChill { get; init; }
    public decimal? OutsideDewpoint { get; init; }
    public TimeOnly? SunriseTime { get; init; }
    public TimeOnly? SunsetTime { get; init; }
}

public sealed class TodaysExtremesData
{
    public WeatherExtremes? OutsideTemperature { get; init; }
    public WeatherExtremes? InsideTemperature { get; init; }
    public WeatherExtremes? OutsideHumidity { get; init; }
    public WeatherExtremes? InsideHumidity { get; init; }
    public WindExtremes? WindSpeed { get; init; }
    public WeatherExtremes? Barometer { get; init; }
    public WeatherExtremes? HeatIndex { get; init; }
    public WeatherExtremes? WindChill { get; init; }
    public WeatherExtremes? DewPoint { get; init; }
    public HighExtreme? SolarRadiation { get; init; }
    public HighExtreme? UvIndex { get; init; }
}

public sealed record WeatherExtremes(
    decimal? High = null, DateTimeOffset? HighTime = null, decimal? Low = null, DateTimeOffset? LowTime = null);

public sealed record WindExtremes(
    decimal? High = null, DateTimeOffset? HighTime = null, decimal? HighDirection = null,
    decimal? Low = null, DateTimeOffset? LowTime = null, decimal? LowDirection = null);

public sealed record HighExtreme(decimal? High = null, DateTimeOffset? HighTime = null);

public sealed class WeatherHighsLowsData
{
    public required DateTimeOffset StartRecordDateTime { get; init; }
    public required DateTimeOffset EndRecordDateTime { get; init; }
    public decimal? BarometerHigh { get; init; }
    public decimal? BarometerLow { get; init; }
    public DateTimeOffset? BarometerHighDateTime { get; init; }
    public DateTimeOffset? BarometerLowDateTime { get; init; }
    public decimal? InsideTemperatureHigh { get; init; }
    public decimal? InsideTemperatureLow { get; init; }
    public DateTimeOffset? InsideTemperatureHighDateTime { get; init; }
    public DateTimeOffset? InsideTemperatureLowDateTime { get; init; }
    public decimal? OutsideTemperatureHigh { get; init; }
    public decimal? OutsideTemperatureLow { get; init; }
    public DateTimeOffset? OutsideTemperatureHighDateTime { get; init; }
    public DateTimeOffset? OutsideTemperatureLowDateTime { get; init; }
    public decimal? InsideHumidityHigh { get; init; }
    public decimal? InsideHumidityLow { get; init; }
    public DateTimeOffset? InsideHumidityHighDateTime { get; init; }
    public DateTimeOffset? InsideHumidityLowDateTime { get; init; }
    public decimal? OutsideHumidityHigh { get; init; }
    public decimal? OutsideHumidityLow { get; init; }
    public DateTimeOffset? OutsideHumidityHighDateTime { get; init; }
    public DateTimeOffset? OutsideHumidityLowDateTime { get; init; }
    public decimal? WindSpeedHigh { get; init; }
    public decimal? WindSpeedLow { get; init; }
    public DateTimeOffset? WindSpeedHighDateTime { get; init; }
    public DateTimeOffset? WindSpeedLowDateTime { get; init; }
    public decimal? WindSpeedHighDirection { get; init; }
    public decimal? WindSpeedLowDirection { get; init; }
    public decimal? SolarRadiationHigh { get; init; }
    public DateTimeOffset? SolarRadiationHighDateTime { get; init; }
    public decimal? UVIndexHigh { get; init; }
    public DateTimeOffset? UVIndexHighDateTime { get; init; }
    public decimal? OutsideHeatIndexHigh { get; init; }
    public decimal? OutsideHeatIndexLow { get; init; }
    public DateTimeOffset? OutsideHeatIndexHighDateTime { get; init; }
    public DateTimeOffset? OutsideHeatIndexLowDateTime { get; init; }
    public decimal? OutsideWindChillHigh { get; init; }
    public decimal? OutsideWindChillLow { get; init; }
    public DateTimeOffset? OutsideWindChillHighDateTime { get; init; }
    public DateTimeOffset? OutsideWindChillLowDateTime { get; init; }
    public decimal? OutsideDewpointHigh { get; init; }
    public decimal? OutsideDewpointLow { get; init; }
    public DateTimeOffset? OutsideDewpointHighDateTime { get; init; }
    public DateTimeOffset? OutsideDewpointLowDateTime { get; init; }
}

public sealed class WeatherHourlyResponse
{
    public required long Id { get; init; }
    public string? StationId { get; init; }
    public required DateTimeOffset PeriodStart { get; init; }
    public double? AvgTemperatureF { get; init; }
    public double? MinTemperatureF { get; init; }
    public double? MaxTemperatureF { get; init; }
    public double? AvgHumidityPercent { get; init; }
    public double? AvgDewPointF { get; init; }
    public double? AvgBarometricPressureInHg { get; init; }
    public double? AvgWindSpeedMph { get; init; }
    public double? MaxWindGustMph { get; init; }
    public int? DominantWindDirectionDegrees { get; init; }
    public double? TotalRainfallInches { get; init; }
    public double? AvgSolarRadiationWm2 { get; init; }
    public double? MaxUvIndex { get; init; }

    internal bool HasFiniteSensorValues() =>
        IsFinite(AvgTemperatureF) &&
        IsFinite(MinTemperatureF) &&
        IsFinite(MaxTemperatureF) &&
        IsFinite(AvgHumidityPercent) &&
        IsFinite(AvgDewPointF) &&
        IsFinite(AvgBarometricPressureInHg) &&
        IsFinite(AvgWindSpeedMph) &&
        IsFinite(MaxWindGustMph) &&
        IsFinite(TotalRainfallInches) &&
        IsFinite(AvgSolarRadiationWm2) &&
        IsFinite(MaxUvIndex);

    private static bool IsFinite(double? value) => value is null || double.IsFinite(value.Value);
}
