# Stimulation-controller firmware

`Stimulation_with_pulse_train_200226/Stimulation_with_pulse_train_200226.ino`
targets an Arduino Uno and communicates at 115200 baud using newline-terminated
ASCII commands.

Upload the repository firmware to use the documented stimulation commands. The
Arduino prints status and acknowledgement lines for diagnostics, but the current
Stimulatrix application uses the original write-only protocol: it opens the port,
sends commands, and does not read or interpret those response lines.

## Commands and responses

```text
A 10 2 0.1 1
ACK A ARMED

STOPA
ACK A STOPPED

STOP
ACK ALL STOPPED

STATUS A
STATE A ARMED

STATUS ALL
STATE ALL A=ARMED B=STOPPED C=STOPPED D=STOPPED E=STOPPED F=STOPPED
```

Channels are `A` through `F`. `ARMED` means that the Uno accepted the settings
and its channel state machine is running; it is not a measurement of current or
voltage at the electrodes. Invalid input returns an `ERR` line.

The command/response examples describe firmware output. They are not consumed by
Stimulatrix; its on-screen indicators reflect the application's requested local
schedule and are not confirmation that the Arduino accepted a command.

