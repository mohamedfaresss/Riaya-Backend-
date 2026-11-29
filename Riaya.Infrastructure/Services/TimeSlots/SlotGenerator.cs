using Microsoft.EntityFrameworkCore;
using Riaya.Domain.Entities;
using Riaya.Persistence.Context;

namespace Riaya.Infrastructure.Services.TimeSlots;

/// <summary>
/// Keeps the next two weeks of bookable slots in place for every active doctor,
/// so the public booking flow never runs dry.
/// Uses the doctor's DoctorSchedule when one exists, otherwise a default working day.
/// </summary>
public static class SlotGenerator
{
    public const int DaysAhead = 14;

    private static readonly int[] DefaultHours = { 9, 10, 11, 14, 15, 16 };
    private const int DefaultSlotMinutes = 60;

    public static async Task<int> GenerateAsync(AppDbContext context, CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;
        var rangeEnd = today.AddDays(DaysAhead + 1);

        var doctors = await context.Doctors
            .Select(d => new { d.Id, d.ClinicId })
            .ToListAsync(cancellationToken);

        if (doctors.Count == 0)
            return 0;

        var schedules = await context.DoctorSchedules
            .Where(s => s.IsActive && !s.IsDeleted)
            .ToListAsync(cancellationToken);

        var existing = await context.TimeSlots
            .Where(t => t.StartAtUtc >= today && t.StartAtUtc < rangeEnd)
            .Select(t => new { t.DoctorId, t.StartAtUtc })
            .ToListAsync(cancellationToken);

        var taken = existing
            .Select(e => (e.DoctorId, e.StartAtUtc))
            .ToHashSet();

        var newSlots = new List<TimeSlot>();

        void Add(Guid doctorId, Guid clinicId, DateTime start, int minutes)
        {
            if (start <= DateTime.UtcNow)
                return;

            if (!taken.Add((doctorId, start)))
                return;

            newSlots.Add(new TimeSlot
            {
                DoctorId = doctorId,
                ClinicId = clinicId,
                StartAtUtc = start,
                EndAtUtc = start.AddMinutes(minutes)
            });
        }

        foreach (var doctor in doctors)
        {
            var doctorSchedules = schedules.Where(s => s.DoctorId == doctor.Id).ToList();

            for (var day = 0; day <= DaysAhead; day++)
            {
                var date = today.AddDays(day);

                if (doctorSchedules.Count == 0)
                {
                    foreach (var hour in DefaultHours)
                        Add(doctor.Id, doctor.ClinicId, date.AddHours(hour), DefaultSlotMinutes);

                    continue;
                }

                foreach (var schedule in doctorSchedules.Where(s => s.DayOfWeek == date.DayOfWeek))
                {
                    var step = schedule.SlotDurationMinutes > 0 ? schedule.SlotDurationMinutes : DefaultSlotMinutes;
                    var cursor = date.Add(schedule.StartTime.ToTimeSpan());
                    var end = date.Add(schedule.EndTime.ToTimeSpan());

                    while (cursor.AddMinutes(step) <= end)
                    {
                        Add(doctor.Id, doctor.ClinicId, cursor, step);
                        cursor = cursor.AddMinutes(step);
                    }
                }
            }
        }

        if (newSlots.Count == 0)
            return 0;

        context.TimeSlots.AddRange(newSlots);
        await context.SaveChangesAsync(cancellationToken);

        return newSlots.Count;
    }
}
