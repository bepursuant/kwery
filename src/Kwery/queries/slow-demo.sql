-- name: Slow query demo
-- description: Waits for the given number of seconds, then returns a row. Run it a few times to see the progress bar use the average run time.
DECLARE @Seconds INT = 5;

DECLARE @Delay CHAR(8) = CONVERT(CHAR(8), DATEADD(SECOND, @Seconds, 0), 108);
WAITFOR DELAY @Delay;
SELECT @Seconds AS waited_seconds, GETDATE() AS finished_at;
