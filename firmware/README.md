# Stimulation-controller firmware

`Stimulation_with_pulse_train_200226/Stimulation_with_pulse_train_200226.ino`
targets an Arduino Uno and communicates at 115200 baud using newline-terminated
ASCII commands.

Upload the repository firmware before using a handshake-enabled Stimulatrix
build. Older firmware accepts start/stop commands but does not acknowledge them;
Stimulatrix will therefore report the controller state as unknown.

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

Stimulatrix makes up to three attempts, allowing 750 ms per attempt. After
connecting, it uses `STATUS ALL` to synchronize all six channel indicators.

