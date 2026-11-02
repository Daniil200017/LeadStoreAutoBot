namespace LeadStoreAutoBot.Models;

/// <summary>
/// Одна единица работы API-режима: «создать проект для телефона X оператором B_».
/// Плоский список таких заданий строится ДО запуска — так проще и считать прогресс,
/// и раскидывать по потокам, и продолжать прерванный прогон.
/// </summary>
public sealed class ApiJob
{
    public required PhoneRecord Rec      { get; init; }
    public required int         RowNum   { get; init; }
    public required string      Phone    { get; init; }
    /// <summary>"O" (основной) | "M" (менеджер).</summary>
    public required string      Ptype    { get; init; }
    /// <summary>B1 / B2 / B3 / B4.</summary>
    public required string      OpPrefix { get; init; }
    /// <summary>rt / bl / mt — код оператора для API.</summary>
    public required string      OpSrc    { get; init; }
    /// <summary>{телефон}_{сайт}_{тип} — имя, которое уходит в API (без B-префикса).</summary>
    public required string      BaseName { get; init; }

    /// <summary>Полное имя проекта как его показывает сервер.</summary>
    public string FullName => $"{OpPrefix}_{BaseName}";

    /// <summary>"" (не трогали) | ok | err | dup | unknown | skipped.</summary>
    public volatile string State = "";

    public string? Error;
    public int Attempts;
}
